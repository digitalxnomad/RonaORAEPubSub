using System.Text.Json.Nodes;
using FluentAssertions;
using PubSubApp.Models;
using PubSubApp.Validation;
using Xunit;

namespace PubSubApp.Tests;

/// MIM-11904: a return carrying order.externalIds TACTILL / VOID PAYMENT gets SLFRFD = "void payment" on
/// every RIMSLF line, tax lines included. RIMTNF and every other field map as a normal return with receipt.
/// Sample is Atreya's store 41100 payload of 12/03 (MIM-11904 comment).
public class VoidPaymentTests
{
    private const string Sample = "void_payment_return.json";
    private const string VoidPaymentRef = "void payment    ";

    private static RecordSet Map(Action<JsonNode>? edit = null)
    {
        string json = File.ReadAllText(Path.Combine(SampleCase.SamplesRoot, "Void Payment", Sample));
        if (edit != null)
        {
            JsonNode root = JsonNode.Parse(json) ?? throw new InvalidOperationException($"{Sample} is empty.");
            edit(root);
            json = root.ToJsonString();
        }

        var mapper = new RetailEventMapper();
        return mapper.MapRetailEventToRecordSet(mapper.ReadRecordSetFromString(json));
    }

    private static List<OrderRecord> Orders(RecordSet result) =>
        result.OrderRecords ?? throw new InvalidOperationException("Mapper returned a RecordSet without OrderRecords.");

    private static List<TenderRecord> Tenders(RecordSet result) =>
        result.TenderRecords ?? throw new InvalidOperationException("Mapper returned a RecordSet without TenderRecords.");

    private static void RemoveVoidMarker(JsonNode root) => root["order"]!.AsObject().Remove("externalIds");

    [Fact]
    public void MapRetailEventToRecordSet_VoidPaymentReturn_EveryRimslfLineHasVoidPaymentReference()
    {
        List<OrderRecord> orders = Orders(Map());

        orders.Should().HaveCountGreaterThan(1).And.OnlyContain(o => o.ReferenceDesc == VoidPaymentRef);
    }

    [Fact]
    public void MapRetailEventToRecordSet_VoidPaymentReturn_TaxLinesIncluded()
    {
        List<OrderRecord> orders = Orders(Map());

        orders.Where(o => o.SKUNumber == "000000000").Should().NotBeEmpty()
            .And.OnlyContain(o => o.ReferenceDesc == VoidPaymentRef);
    }

    [Fact]
    public void MapRetailEventToRecordSet_VoidPaymentReturn_MapsAsReturnWithReceipt()
    {
        OrderRecord sku = Orders(Map()).Single(o => o.SKUNumber == "000123458");

        new[] { sku.TransType, sku.LineType, sku.QuantityNegativeSign, sku.OriginalTxStore, sku.OriginalTxNumber }
            .Should().Equal("11", "11", "-", "41100", "00191");
    }

    [Fact]
    public void MapRetailEventToRecordSet_VoidPaymentReturn_TendersMatchPlainReturn()
    {
        List<TenderRecord> voided = Tenders(Map());
        List<TenderRecord> plain = Tenders(Map(RemoveVoidMarker));

        voided.Should().BeEquivalentTo(plain, o => o.WithStrictOrdering());
    }

    [Fact]
    public void MapRetailEventToRecordSet_VoidPaymentReturn_OnlySlfrfdDiffersFromPlainReturn()
    {
        List<OrderRecord> voided = Orders(Map());
        List<OrderRecord> plain = Orders(Map(RemoveVoidMarker));

        voided.Should().BeEquivalentTo(plain, o => o.WithStrictOrdering().Excluding(r => r.ReferenceDesc));
    }

    [Fact]
    public void MapRetailEventToRecordSet_ReturnWithoutVoidMarker_HasNoVoidPaymentReference()
    {
        List<OrderRecord> orders = Orders(Map(RemoveVoidMarker));

        orders.Should().OnlyContain(o => o.ReferenceDesc == "");
    }

    [Fact]
    public void MapRetailEventToRecordSet_SaleWithVoidMarker_HasNoVoidPaymentReference()
    {
        RecordSet result = Map(root =>
        {
            root["transaction"]!["transactionType"] = "SALE";
            root["transaction"]!["subType"] = "SALE";
        });

        Orders(result).Should().NotContain(o => o.ReferenceDesc == VoidPaymentRef);
    }

    [Fact]
    public void MapRetailEventToRecordSet_VoidPaymentReturn_OutputPassesValidation()
    {
        RecordSetValidator.ValidateRecordSetOutput(Map()).Should().BeEmpty();
    }
}
