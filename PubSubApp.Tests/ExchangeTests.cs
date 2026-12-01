using System.Text.Json.Nodes;
using FluentAssertions;
using PubSubApp.Models;
using PubSubApp.Validation;
using Xunit;

namespace PubSubApp.Tests;

/// MIM-11664: an exchange arrives as two payloads. The return leg (transactionType EXCHANGE) maps exactly
/// like a return with receipt; the sale leg (SALE + order.externalIds TACTILL / EXCHANGE) maps as a normal
/// sale with SLFRFD = the return leg's MMS correlation ID. Tenders pass through unchanged on both legs.
/// Samples are the store 170 PPR transactions of 11/30 (MIM-11664 attachments).
public class ExchangeTests
{
    private static RecordSet Map(string sample, Action<JsonNode>? edit = null)
    {
        string json = File.ReadAllText(Path.Combine(SampleCase.SamplesRoot, "Exchanges", sample));
        if (edit != null)
        {
            JsonNode root = JsonNode.Parse(json) ?? throw new InvalidOperationException($"{sample} is empty.");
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

    private static OrderRecord SkuLine(RecordSet result, string lineType) =>
        Orders(result).Single(o => o.LineType == lineType);

    [Theory]
    [InlineData("exchange_even_return.json", "RRT00206", "00500")]
    [InlineData("exchange_customer_owes_return.json", "RRT00204", "00503")]
    [InlineData("exchange_rona_owes_return.json", "RRT00204", "00506")]
    public void MapRetailEventToRecordSet_ExchangeReturnLeg_MapsAsReturnWithReceipt(string sample, string reason, string originalTxNumber)
    {
        OrderRecord line = SkuLine(Map(sample), "11");

        new[] { line.TransType, line.QuantityNegativeSign, line.ReasonCode?.Trim(), line.OriginalTxStore, line.OriginalTxNumber }
            .Should().Equal("11", "-", reason, "00170", originalTxNumber);
    }

    [Fact]
    public void MapRetailEventToRecordSet_ExchangeReturnLeg_TendersPassThroughAsRefund()
    {
        List<TenderRecord> tenders = Tenders(Map("exchange_rona_owes_return.json"));

        tenders.Select(t => (t.TransactionType, t.FundCode, t.Amount, t.AmountNegativeSign))
            .Should().Equal(("11", "MI", "00000007055", "-"), ("11", "CA", "00000013660", "-"));
    }

    [Fact]
    public void MapRetailEventToRecordSet_ExchangeReturnLeg_HasNoReference()
    {
        Orders(Map("exchange_rona_owes_return.json")).Should().OnlyContain(o => o.ReferenceDesc == "");
    }

    [Theory]
    [InlineData("exchange_even_sale.json", "617000850501    ")]
    [InlineData("exchange_customer_owes_sale.json", "617000850504    ")]
    [InlineData("exchange_rona_owes_sale.json", "617000850507    ")]
    public void MapRetailEventToRecordSet_ExchangeSaleLeg_SkuLineCarriesReturnLegMmsId(string sample, string expected)
    {
        SkuLine(Map(sample), "01").ReferenceDesc.Should().Be(expected);
    }

    [Fact]
    public void MapRetailEventToRecordSet_ExchangeSaleLeg_FeeAndTaxLinesHaveNoReference()
    {
        List<OrderRecord> nonSku = Orders(Map("exchange_customer_owes_sale.json")).Where(o => o.LineType != "01").ToList();

        nonSku.Select(o => o.LineType).Should().Contain(["83", "XG", "XR"]);
        nonSku.Should().OnlyContain(o => o.ReferenceDesc == "");
    }

    [Fact]
    public void MapRetailEventToRecordSet_ExchangeSaleLeg_TendersPassThroughAsSale()
    {
        List<TenderRecord> tenders = Tenders(Map("exchange_customer_owes_sale.json"));

        tenders.Should().OnlyContain(t => t.TransactionType == "01" && t.AmountNegativeSign == "");
        tenders.Select(t => (t.FundCode, t.Amount))
            .Should().Equal(("CA", "00000019465"), ("PR", "00000000002"), ("MI", "00000006271"));
    }

    [Fact]
    public void MapRetailEventToRecordSet_SaleWithCorrelationIdsButNoExchangeMarker_HasNoReference()
    {
        RecordSet result = Map("exchange_rona_owes_sale.json", root => root.AsObject().Remove("order"));

        SkuLine(result, "01").ReferenceDesc.Should().Be("");
    }

    [Fact]
    public void MapRetailEventToRecordSet_ExchangeSaleWithoutMmsCorrelationId_LeavesReferenceBlank()
    {
        RecordSet result = Map("exchange_rona_owes_sale.json", root => root["references"]!.AsObject().Remove("correlationIds"));

        SkuLine(result, "01").ReferenceDesc.Should().Be("");
    }

    [Fact]
    public void MapRetailEventToRecordSet_ExchangeReturnWithoutOriginalEvent_MapsAsReturnWithZeroOriginal()
    {
        RecordSet result = Map("exchange_rona_owes_return.json", root =>
        {
            root["transaction"]!["subType"] = "EXCHANGE_NO_RECEIPT";
            root["references"]!.AsObject().Remove("originalEvent");
        });
        OrderRecord line = SkuLine(result, "11");

        new[] { line.TransType, line.QuantityNegativeSign, line.OriginalTxStore, line.OriginalTxNumber }
            .Should().Equal("11", "-", "00000", "00000");
    }

    [Theory]
    [InlineData("exchange_even_return.json")]
    [InlineData("exchange_even_sale.json")]
    [InlineData("exchange_customer_owes_return.json")]
    [InlineData("exchange_customer_owes_sale.json")]
    [InlineData("exchange_rona_owes_return.json")]
    [InlineData("exchange_rona_owes_sale.json")]
    public void MapRetailEventToRecordSet_ExchangeLeg_OutputPassesValidation(string sample)
    {
        RecordSetValidator.ValidateRecordSetOutput(Map(sample)).Should().BeEmpty();
    }
}
