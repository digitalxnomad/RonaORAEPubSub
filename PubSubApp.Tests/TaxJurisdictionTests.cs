using System.Text.Json.Nodes;
using FluentAssertions;
using PubSubApp.Models;
using Xunit;

namespace PubSubApp.Tests;

/// Events without businessContext.store.taxArea: when every tax names its own jurisdiction, tax lines are
/// built per jurisdiction (FED -> XG, PQ -> XQ, ...) instead of one summed per-item line that defaulted
/// to XH. Sample is store 83224's Web Tendering refund of 11/30 (Srinivas, 12/17; one of ~15 Rona flagged).
public class TaxJurisdictionTests
{
    private const string Sample = "wt_refund_qc_no_taxarea.json";

    private static List<OrderRecord> TaxLines(Action<JsonNode>? edit = null)
    {
        string json = File.ReadAllText(Path.Combine(SampleCase.SamplesRoot, "Tax Jurisdiction", Sample));
        if (edit != null)
        {
            JsonNode root = JsonNode.Parse(json) ?? throw new InvalidOperationException($"{Sample} is empty.");
            edit(root);
            json = root.ToJsonString();
        }

        var mapper = new RetailEventMapper();
        RecordSet result = mapper.MapRetailEventToRecordSet(mapper.ReadRecordSetFromString(json));
        List<OrderRecord> orders = result.OrderRecords
            ?? throw new InvalidOperationException("Mapper returned a RecordSet without OrderRecords.");
        return orders.Where(o => o.LineType is not null && o.LineType.StartsWith('X')).ToList();
    }

    private static JsonNode Taxes(JsonNode root) => root["transaction"]!["items"]![0]!["taxes"]!;

    [Fact]
    public void MapRetailEventToRecordSet_QcTaxesWithoutTaxArea_WritesXgAndXqLines()
    {
        List<OrderRecord> taxLines = TaxLines();

        taxLines.Select(t => (t.LineType, t.TaxAuthCode, t.TaxRateCode, t.ExtendedValue, t.ExtendedValueNegativeSign))
            .Should().Equal(
                ("XG", "FED   ", "GST   ", "00000000170", "-"),
                ("XQ", "PQ    ", "PST   ", "00000000339", "-"));
    }

    [Fact]
    public void MapRetailEventToRecordSet_QcTaxesWithoutTaxArea_NoXhLine()
    {
        List<OrderRecord> taxLines = TaxLines();

        taxLines.Should().NotContain(t => t.LineType == "XH");
    }

    [Fact]
    public void MapRetailEventToRecordSet_QcTaxesWithTaxArea_SameLinesAsWithout()
    {
        List<OrderRecord> withoutArea = TaxLines();
        List<OrderRecord> withArea = TaxLines(root => root["businessContext"]!["store"]!["taxArea"] = "QC");

        withArea.Should().BeEquivalentTo(withoutArea, o => o.WithStrictOrdering());
    }

    [Fact]
    public void MapRetailEventToRecordSet_TaxWithoutJurisdiction_KeepsPerItemLine()
    {
        List<OrderRecord> taxLines = TaxLines(root => Taxes(root)[1]!.AsObject().Remove("jurisdiction"));

        taxLines.Should().ContainSingle().Which.ExtendedValue.Should().Be("00000000509");
    }
}
