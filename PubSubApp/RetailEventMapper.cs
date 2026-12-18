using System.Text.Json;
using PubSubApp.Models;

namespace PubSubApp;

/// <summary>
/// Maps ORAE RetailEvent input to RIMSLF/RIMTNF RecordSet output.
/// </summary>
class RetailEventMapper
{
    public RecordSet MapRetailEventToRecordSet(RetailEvent retailEvent)
    {
        // ── transactionBurned: early-return path ──
        // Burned transactions produce only a single TenderRecord with TNFTTP = "99"
        if (retailEvent.EventSubType == "transactionBurned")
        {
            return MapTransactionBurned(retailEvent);
        }

        // Check for employee discount (will set SLFPVC and affect SLFTTP/SLFLNT)
        bool hasEmployeeDiscount = HasEmployeeDiscount(retailEvent);

        // Payment On Account (POA): order.externalIds contains TACTILL / PAYMENT_ON_ACCOUNT_ORDER.
        // When true, specific SLF fields are overridden per the POA mapping spec (tender file unaffected).
        bool isPaymentOnAccount = IsPaymentOnAccount(retailEvent);

        // Void gift card (MIM-11789): order.externalIds contains TACTILL / VOID_GC_ORDER. Both RIMTNF
        // tender lines get TNFTTP = "11" and TNFAUT = the line's own TNFAMT as 6 digits.
        bool isVoidGiftCard = IsVoidGiftCard(retailEvent);

        // Void payment (MIM-11904): a return carrying TACTILL / VOID PAYMENT in order.externalIds. Every
        // RIMSLF line (SKU, fee and tax) gets SLFRFD = "void payment"; everything else maps as a return.
        bool isVoidPayment = IsReturnTransactionType(retailEvent.Transaction?.TransactionType) && IsVoidPayment(retailEvent);

        // Exchange (MIM-11664): two payloads. The return leg is transactionType EXCHANGE and maps exactly
        // like a return with receipt. The sale leg is a SALE carrying TACTILL / EXCHANGE in order.externalIds
        // (the return leg carries the marker too, so the transaction type is what tells them apart); it maps
        // as a normal sale except that SLFRFD names the return leg by its MMS correlation ID.
        bool isExchangeSale = retailEvent.Transaction?.TransactionType == "SALE" && IsExchangeOrder(retailEvent);
        string exchangeReturnMmsId = isExchangeSale ? GetMmsCorrelationId(retailEvent) ?? "" : "";
        if (isExchangeSale && exchangeReturnMmsId.Length == 0)
        {
            SimpleLogger.LogWarning("⚠ Exchange sale has no MMS correlationId; SLFRFD left blank");
        }
        if (retailEvent.Transaction?.TransactionType == "EXCHANGE" &&
            retailEvent.Transaction.SubType != "EXCHANGE_WITH_RECEIPT")
        {
            // Out of scope for MIM-11664; mapped as a return so it still reaches MMS (zeros for the
            // original transaction when there is no originalEvent, as on RETURN_NO_RECEIPT).
            SimpleLogger.LogWarning($"⚠ Exchange subType '{retailEvent.Transaction.SubType}' is not EXCHANGE_WITH_RECEIPT; mapped as a return");
        }

        // Tax-exemption transaction (Ontario First Nation partial exemption): when true, every SKU line
        // gets SLFTE1/2/N populated (outside Ontario SLFTE1/2 only where that SKU's tax is exempted),
        // and the SKU whose taxes[].status == "A" gets SLFTX3 = "O".
        bool isTaxExemptTransaction = retailEvent.Transaction?.Qualifiers?.IsTaxExemptTransaction == true;

        // Check for gift card tender
        bool hasGiftCardTender = HasGiftCardTender(retailEvent);

        // Check for customer ID (currently always blank, but ready for future)
        bool hasCustomerId = !string.IsNullOrEmpty(GetCustomerId(retailEvent));

        string mappedTransactionTypeSLFTTP = retailEvent.Transaction?.TransactionType != null ?
            MapTransTypeSLFTTP(retailEvent.Transaction.TransactionType, hasEmployeeDiscount) : "01";
        string mappedTransactionTypeSLFLNT = retailEvent.Transaction?.TransactionType != null ?
            MapTransTypeSLFLNT(retailEvent.Transaction.TransactionType, hasEmployeeDiscount, hasGiftCardTender, hasCustomerId) : "01";

        // Parse storeId as integer for PolledStore fields
        int? polledStoreInt = null;
        if (int.TryParse(retailEvent.BusinessContext?.Store?.StoreId, out int storeId))
        {
            polledStoreInt = storeId;
        }

        // Apply timezone adjustment using ORAE timeZone (IANA), falling back to store region heuristic
        DateTime transactionDateTime = ApplyTimezoneAdjustment(
            retailEvent.OccurredAt.UtcDateTime,
            retailEvent.BusinessContext?.Store?.TimeZone,
            retailEvent.BusinessContext?.Store?.StoreId);

        // Get date/time values from adjusted transaction time
        int pollCen = 1;  // Always 1 per specification
        int pollDate = GetDateAsInt(transactionDateTime); // SLFPDT - Use adjusted transaction date
        int createCen = 1;  // Always 1 per specification
        int createDate = pollDate;
        int createTime = GetTimeAsInt(transactionDateTime);

        // SLFSPS - SalesPerson: always the last 5 digits of actor.cashier.loginId, right-justified.
        // The register is never used. It was, whenever the register id started with "8" on the
        // assumption that meant self-checkout, but an ACO transaction rings on register 85 too —
        // so that heuristic printed the register for a human cashier. Truncation takes the last 5,
        // not the first: loginId 6005100 is salesperson 05100.
        string cashierLoginId = retailEvent.Actor?.Cashier?.LoginId ?? "";
        string? salesPersonId = cashierLoginId.Length > 5
            ? cashierLoginId.Substring(cashierLoginId.Length - 5)
            : PadNumeric(cashierLoginId, 5);

        // SLFOTS/SLFOTD/SLFOTR/SLFOTT — original-transaction reference, shared by every SKU and
        // tax record. Sales print zeros. Returns identify the original sale via
        // references.originalEvent (present only on RETURN_WITH_RECEIPT; RETURN_NO_RECEIPT prints
        // zeros). VOIDs reference the current transaction itself.
        string origTxStore = "00000", origTxDate = "000000", origTxRegister = "000", origTxNumber = "00000";
        if (mappedTransactionTypeSLFTTP == "11") // RETURN
        {
            var origEvent = retailEvent.References?.OriginalEvent;
            if (origEvent != null)
            {
                origTxStore = PadNumeric(origEvent.StoreId, 5) ?? "00000";
                origTxDate = DateTime.TryParse(origEvent.BusinessDay, out DateTime origDay)
                    ? origDay.ToString("yyMMdd")
                    : "000000";
                origTxRegister = PadNumeric(origEvent.RegisterId, 3) ?? "000";
                origTxNumber = PadNumeric(origEvent.SequenceNumber?.ToString(), 5) ?? "00000";
            }
        }
        else if (mappedTransactionTypeSLFTTP == "87" || mappedTransactionTypeSLFTTP == "88") // Current/Post VOID
        {
            origTxStore = PadOrTruncate(retailEvent.BusinessContext?.Store?.StoreId, 5) ?? "00000";
            origTxDate = transactionDateTime.ToString("yyMMdd");
            origTxRegister = PadOrTruncate(retailEvent.BusinessContext?.Workstation?.RegisterId, 3) ?? "000";
            origTxNumber = PadNumeric(retailEvent.BusinessContext?.Workstation?.SequenceNumber?.ToString(), 5) ?? "00000";
        }

        var recordSet = new RecordSet
        {
            OrderRecords = new List<OrderRecord>(),
            TenderRecords = new List<TenderRecord>()
        };

        // ADJUSTMENT leg pairing, derived from the payload's own explicit link.
        AdjustmentPairing adjustmentPairing = AdjustmentPairing.Build(retailEvent);

        // Temporary lists to group records by type
        List<OrderRecord> itemRecords = new List<OrderRecord>();
        List<OrderRecord> taxRecords = new List<OrderRecord>();
        // Store computed TaxRateCode per item (for use by tax records)
        string lastComputedTaxRateCode = "";

        // Map ALL items (not just first one) - create one OrderRecord per item
        if (retailEvent.Transaction?.Items != null && retailEvent.Transaction.Items.Count > 0)
        {
            foreach (var item in retailEvent.Transaction.Items)
            {
                // Per-item SODA / Endless Aisle / Web Tendering detection via item.altIds. Mutually
                // exclusive: all three read altIds sodaType, which carries one of "SODA",
                // "ENDLESS_AISLE" or "WEB_TENDERING".
                bool isSodaItem = IsItemSoda(item);
                bool isEndlessAisleItem = IsItemEndlessAisle(item);
                bool isWebTenderingItem = IsItemWebTendering(item);

                // An Endless Aisle order is always a regular-price sale: the price vehicle is forced
                // to REG:ORG and whatever OREA passes is ignored. Everything keyed off the price
                // vehicle follows from this one value -- SLFPVC/SLFREF, the SLFADP zeroing rule, and
                // the POV0/IDS0 reason codes. Reading the raw payload in those places instead would
                // let an OVD:OVR EA sale keep an override reason the line no longer represents.
                string effectivePriceVehicle = isEndlessAisleItem
                    ? "REG:ORG"
                    : (item.Pricing?.PriceVehicle ?? "");
                bool isSodaDeposit = isSodaItem && IsItemSodaDeposit(item);
                string sodaRefId = isSodaItem ? (GetItemSodaRefId(item) ?? "") : "";

                var orderRecord = new OrderRecord
                {
                    // Required Fields - per CSV specs
                    // EPP items (x-epp-coverage-identifier = "9") get SLFTTP = "21" and SLFLNT = "21"
                    // GC activation items get SLFTTP = "01" and SLFLNT = "45"
                    TransType = GetEPPCoverageIdentifier(item) == "9" ? "21" : IsGiftCardActivation(item) ? "01" : mappedTransactionTypeSLFTTP,
                    LineType = GetEPPCoverageIdentifier(item) == "9" ? "21" : IsGiftCardActivation(item) ? "45" : mappedTransactionTypeSLFLNT,
                    TransDate = transactionDateTime.ToString("yyMMdd"), // TNFTDT - Use timezone-adjusted date
                    TransTime = transactionDateTime.ToString("HHmmss"),
                    // Transaction Identification - with proper padding
                    TransNumber = PadNumeric(retailEvent.BusinessContext?.Workstation?.SequenceNumber?.ToString(), 5),
                    TransSeq = "00000", // Placeholder - will be updated after grouping
                    RegisterID = PadNumeric(retailEvent.BusinessContext?.Workstation?.RegisterId, 3),

                    // Store Information
                    PolledStore = polledStoreInt,
                    PollCen = pollCen,
                    PollDate = pollDate,
                    CreateCen = createCen,
                    CreateDate = createDate,
                    CreateTime = createTime,

                    // Status - default to active (space for active)
                    Status = " "
                };

                // Track source lineId and parentLineId for console output
                orderRecord.SourceLineId = item.LineId;
                orderRecord.SourceParentLineId = item.ParentLineId;

                // SKU Number - 9-digits with leading zeros
                orderRecord.SKUNumber = PadNumeric(item.Item?.Sku, 9);

                // Return semantics apply to every line of a RETURN, but only to the return leg of a
                // price ADJUSTMENT (the sale leg prints as a sale, TTP 11 aside).
                bool isReturnLine = IsReturnLine(retailEvent, item, adjustmentPairing);

                // Price adjustment sale leg: SLFLNT drops to the sale line type while SLFTTP stays 11.
                bool isAdjustmentSaleLeg = retailEvent.Transaction?.TransactionType == "ADJUSTMENT" && !isReturnLine;
                if (isAdjustmentSaleLeg && orderRecord.LineType == mappedTransactionTypeSLFLNT)
                {
                    orderRecord.LineType = "01";
                }

                // TACO-75: MMS reads the sale leg as a price override of the returned price, so it
                // carries OVD:OVR whatever vehicle the payload sends (REG:ORG in every capture).
                if (isAdjustmentSaleLeg)
                {
                    effectivePriceVehicle = "OVD:OVR";
                }

                // Quantity - 9-digits without decimal (multiply by 100)
                if (item.Quantity != null)
                {
                    decimal qtyValue = item.Quantity.Value;
                    bool isNegative = qtyValue < 0;
                    int qtyCents = (int)(Math.Abs(qtyValue) * 100);

                    orderRecord.Quantity = qtyCents.ToString().PadLeft(9, '0');
                    // SLFQTN: "-" on return lines, "" for all else
                    orderRecord.QuantityNegativeSign = isReturnLine ? "-" : "";
                }

                // Original Price - 9-digits without decimal
                if (item.Pricing?.OriginalUnitPrice?.Value != null)
                {
                    var (amount, sign) = FormatCurrencyWithSign(item.Pricing.OriginalUnitPrice.Value, 9);
                    orderRecord.OriginalPrice = amount;
                    orderRecord.OriginalPriceNegativeSign = sign;
                    orderRecord.OriginalRetail = amount; // SLFORT same as SLFORG
                    orderRecord.OriginalRetailNegativeSign = sign;
                }

                // SLFSEL - Item Sell Price - 9-digits without decimal
                // Use override price if it exists and is non-zero; otherwise use UnitPrice
                // Check both pricing.override and pricing.priceOverride.overrideUnitPrice
                decimal overridePrice = 0;
                bool hasOverride = false;
                string? overridePriceValue = null;

                // First check priceOverride.overrideUnitPrice (new structure)
                if (item.Pricing?.PriceOverride?.OverrideUnitPrice?.Value != null &&
                    decimal.TryParse(item.Pricing.PriceOverride.OverrideUnitPrice.Value, out overridePrice) &&
                    overridePrice != 0)
                {
                    hasOverride = true;
                    overridePriceValue = item.Pricing.PriceOverride.OverrideUnitPrice.Value;
                }
                // Fallback to pricing.override (legacy structure)
                else if (item.Pricing?.Override?.Value != null &&
                    decimal.TryParse(item.Pricing.Override.Value, out overridePrice) &&
                    overridePrice != 0)
                {
                    hasOverride = true;
                    overridePriceValue = item.Pricing.Override.Value;
                }

                // Gift card activation items: SLFSEL/SLFEXT use OriginalUnitPrice (the value loaded
                // onto the card), not UnitPrice. For a Promo GC the customer pays $0 (UnitPrice=0)
                // while the card is loaded with OriginalUnitPrice; for a standard GC the two are equal.
                bool isGiftCardActivationItem = IsGiftCardActivation(item);

                string? sellPriceSource = isGiftCardActivationItem
                    ? item.Pricing?.OriginalUnitPrice?.Value
                    : hasOverride
                        ? overridePriceValue
                        : item.Pricing?.UnitPrice?.Value;

                if (sellPriceSource != null)
                {
                    var (amount, sign) = FormatCurrencyWithSign(sellPriceSource, 9);
                    orderRecord.ItemSellPrice = amount;
                    orderRecord.SellPriceNegativeSign = sign;
                }

                // SLFEXT - Extended Value - 11-digits without decimal
                // Quantity * Override (if exists and non-zero), otherwise Quantity * UnitPrice
                decimal extendedValue = 0;
                if (item.Quantity?.Value != null)
                {
                    decimal quantity = item.Quantity.Value;

                    if (isGiftCardActivationItem &&
                        decimal.TryParse(item.Pricing?.OriginalUnitPrice?.Value, out decimal gcOriginalUnitPrice))
                    {
                        extendedValue = quantity * gcOriginalUnitPrice;
                    }
                    else if (hasOverride)
                    {
                        extendedValue = quantity * overridePrice;
                    }
                    else if (item.Pricing?.UnitPrice?.Value != null &&
                             decimal.TryParse(item.Pricing.UnitPrice.Value, out decimal unitPriceVal))
                    {
                        extendedValue = quantity * unitPriceVal;
                    }
                }

                var (amountExt, signExt) = FormatCurrencyWithSign(extendedValue.ToString("F2"), 11);
                orderRecord.ExtendedValue = amountExt;
                orderRecord.ExtendedValueNegativeSign = signExt;

                // Override Price - 9-digit format without decimal, default to zeros if not present
                var (overrideAmt, overrideSign) = FormatCurrencyWithSign(overridePrice.ToString("F2"), 9);
                orderRecord.OverridePrice = overrideAmt;
                orderRecord.OverridePriceNegativeSign = overrideSign;

                // SLFDSA - Discount Amount should always be 9 zeros for order records
                // SLFDST - Discount Type should always be blank for order records
                orderRecord.DiscountAmount = "000000000";
                orderRecord.DiscountType = "";
                orderRecord.DiscountAmountNegativeSign = "";

                // Item Scanned Y/N
                // SLFSCN - "Y" if item.gtin > 0, otherwise "N"
                bool hasGtin = !string.IsNullOrEmpty(item.Item?.Gtin) &&
                    decimal.TryParse(item.Item.Gtin, out decimal gtinVal) && gtinVal > 0;
                orderRecord.ItemScanned = hasGtin ? "Y" : "N";

                // Price Vehicle Code (SLFPVC) and Reference (SLFREF) - parse from pricing.priceVehicle
                // Format: "LEFT:RIGHT" where LEFT goes to SLFPVC (4 chars) and RIGHT goes to SLFREF (12 chars)
                if (!string.IsNullOrEmpty(effectivePriceVehicle))
                {
                    string[] parts = effectivePriceVehicle.Split(':');
                    if (parts.Length == 2)
                    {
                        orderRecord.PriceVehicleCode = PadOrTruncate(parts[0], 4); // Left side to SLFPVC
                        orderRecord.PriceVehicleReference = PadOrTruncate(parts[1], 12); // Right side to SLFREF
                    }
                    else
                    {
                        // If format is incorrect, pad the whole value to SLFPVC
                        orderRecord.PriceVehicleCode = PadOrTruncate(effectivePriceVehicle, 4);
                        orderRecord.PriceVehicleReference = PadOrTruncate("", 12);
                    }
                }
                else
                {
                    // Fallback: use "EMP" for employee discounts if priceVehicle not provided
                    orderRecord.PriceVehicleCode = hasEmployeeDiscount ? PadOrTruncate("EMP", 4) : PadOrTruncate("", 4);
                    orderRecord.PriceVehicleReference = PadOrTruncate("", 12);
                }

                // SLFADC - Additional Code: "####" when POS price != regular retail, "0000" when regular price
                bool isRegularPrice = true;
                if (item.Pricing?.OriginalUnitPrice?.Value != null &&
                    item.Pricing?.UnitPrice?.Value != null &&
                    decimal.TryParse(item.Pricing.OriginalUnitPrice.Value, out decimal origPriceAdc) &&
                    decimal.TryParse(item.Pricing.UnitPrice.Value, out decimal unitPriceAdc))
                {
                    isRegularPrice = (unitPriceAdc == origPriceAdc);
                }
                orderRecord.AdCode = isRegularPrice ? "0000" : "####";

                // SLFADP - Ad Price: "000000000" when PVCode is REG or MAN, otherwise unit price
                string pvCode = orderRecord.PriceVehicleCode?.Trim() ?? "";
                if (pvCode == "REG" || pvCode == "MAN")
                {
                    orderRecord.AdPrice = "000000000"; // 9 zeros for REG or MAN
                    orderRecord.AdPriceNegativeSign = ""; // Empty sign
                }
                else
                {
                    // Use unit price formatted as 9-digit currency
                    if (item.Pricing?.UnitPrice?.Value != null)
                    {
                        var (amount, sign) = FormatCurrencyWithSign(item.Pricing.UnitPrice.Value, 9);
                        orderRecord.AdPrice = amount;
                        orderRecord.AdPriceNegativeSign = sign;
                    }
                    else
                    {
                        orderRecord.AdPrice = "000000000";
                        orderRecord.AdPriceNegativeSign = "";
                    }
                }

                // Parse item-level taxes (returns computed TaxRateCode for tax records)
                lastComputedTaxRateCode = ParseItemTaxes(item, orderRecord, retailEvent);

                // Reference fields
                orderRecord.ReferenceCode = ""; // SLFRFC - Always empty string
                // SLFRFD - blank, except the exchange sale leg (the return leg's 12-character MMS ID, padded
                // to 16). SODA / Endless Aisle / Web Tendering lines overwrite it with their own reference below.
                orderRecord.ReferenceDesc = isExchangeSale ? PadOrTruncate(exchangeReturnMmsId, 16) : "";

                // SLFOTS, SLFOTD, SLFOTR, SLFOTT - original-transaction reference (computed once above)
                orderRecord.OriginalTxStore = origTxStore;
                orderRecord.OriginalTxDate = origTxDate;
                orderRecord.OriginalTxRegister = origTxRegister;
                orderRecord.OriginalTxNumber = origTxNumber;

                // === CSV-specified field mappings ===

                // Customer fields - per CSV rules
                orderRecord.CustomerName = ""; // SLFCNM - Always blank
                // SLFNUM - 10-digit customer number with leading zeros, blank if no customer
                string customerId = GetCustomerId(retailEvent);
                orderRecord.CustomerNumber = !string.IsNullOrEmpty(customerId)
                    ? customerId.PadLeft(10, '0')
                    : "";

                // SLFZIP - 9 spaces + EPP coverage identifier digit (10 chars total)
                // Value comes directly from x-epp-coverage-identifier attribute
                // Defaults to "0" when attribute is not present
                string eppDigit = GetEPPCoverageIdentifier(item) ?? "0";
                orderRecord.ZipCode = "         " + eppDigit; // 9 spaces + digit

                // Till/Clerk - SLFCLK (from till number) - right justified with zeros
                orderRecord.Clerk = PadNumeric(retailEvent.BusinessContext?.Workstation?.RegisterId, 5);

                // Employee fields - per CSV rules
                orderRecord.EmployeeCardNumber = 0; // SLFECN - Set to zero

                // UPC Code - SLFUPC - from item.gtin, rightmost 13 chars (chop left if longer), pad left with zeros if shorter
                orderRecord.UPCCode = !string.IsNullOrEmpty(item.Item?.Gtin)
                    ? item.Item.Gtin.Length > 13
                        ? item.Item.Gtin.Substring(item.Item.Gtin.Length - 13)
                        : item.Item.Gtin.PadLeft(13, '0')
                    : "0000000000000";

                // Email - SLFEML (for ereceipt)
                orderRecord.EReceiptEmail = ""; // Default blank, TODO: populate if ereceipt scenario

                // Reason codes - SLFRSN (16 chars, left justified)
                // RRT0 = Return, POV0 = Price Override (OVD:OVR), IDS0 = Manual Discount, VOD0 = Post Voided
                string reasonCode = "                "; // 16 blank spaces default
                string transType = retailEvent.Transaction?.TransactionType ?? "";
                string priceVehicle = effectivePriceVehicle;
                string pvCodeForRsn = orderRecord.PriceVehicleCode?.Trim() ?? "";
                string overrideReason = item.Pricing?.PriceOverride?.Reason ?? "";

                if (IsReturnTransactionType(transType))
                    reasonCode = "RRT0" + (item.Return?.Reason ?? ""); // RRT0 + return.reason (e.g. "RRT00204"), same shape as POV0 below
                else if (transType == "ADJUSTMENT" && isReturnLine)
                    reasonCode = "RRT02010"; // TACO-75: return.reason is a PRPORS price-override code (e.g. 1502), not a return reason; 2010 = "Price"
                else if (transType == "ADJUSTMENT")
                {
                    // Sale leg: POV0 + return.reason, as on any price override. A leg that carries
                    // no reason of its own takes its partner's.
                    string adjReason = item.Return?.Reason
                        ?? adjustmentPairing.PairOf(item)?.Return?.Reason
                        ?? "";
                    reasonCode = "POV0" + adjReason;
                }
                else if (transType == "VOID")
                    reasonCode = "VOD0";
                else if (priceVehicle == "OVD:OVR")
                    reasonCode = "POV0" + overrideReason; // POV0 + priceOverride.reason (e.g. "POV01504")
                else if (pvCodeForRsn == "MAN")
                    reasonCode = "IDS0" + overrideReason;
                // PadOrTruncate, not PadRight: RRT0/POV0/IDS0 now append a payload-supplied reason
                // of unbounded length, and SLFRSN is a fixed 16. An over-long value fails
                // RecordSetValidator, and the production subscriber ACKs and DROPS a failing
                // message — so an unusual reason code would silently lose the whole transaction.
                orderRecord.ReasonCode = PadOrTruncate(reasonCode, 16);

                // Tax exemption fields - SLFTE1, SLFTE2, SLFTEN
                // Populated on every SKU line when the transaction is a tax-exemption transaction;
                // otherwise blank. Which of the three identifies the exemption is province-specific
                // (MIM-10984), so a field with no role in a province is blanked rather than filled
                // from a source that happens to be present:
                //   ON      SLFTE1 <- taxExemption.certificateId, SLFTE2 <- band, SLFTEN <- name
                //   QC, BC  SLFTE1 <- taxExemption.certificateId; SLFTE2 and SLFTEN blank
                //   BC FIRST_NATION  SLFTE1 <- certificateId, SLFTE2 blank, SLFTEN <- customerName,
                //                    else bandName - sales audit keys First Nation off SLFTEN (MIM-11473)
                //   QC FIRST_NATION_PARTIAL  SLFTEN <- x-tax-exemption-customerName (MIM-11421)
                //   AB      SLFTE2 <- extensions.x-tax-exemption-band; SLFTE1 and SLFTEN blank
                //   MB, SK  PST only: SLFTE1 <- certificateId; SLFTE2 and SLFTEN blank
                //   MB, SK, AB PROVINCIAL_GOVERNMENT (GST only): SLFTE2 <- certificateId; SLFTE1 and SLFTEN
                //           blank (MIM-11502; AB MIM-11517, where Order Service sends certificateId "GST exempt")
                // Outside Ontario the IDs follow the SKU's own exempted tax (MIM-11567): SLFTE1 only when
                // the SKU has a provincial (PST/QST) tax with status "A", SLFTE2 only when it has a GST
                // one - the same taxes that set SLFTX1/SLFTX2. Ontario keeps both on every SKU line, and so
                // do FIRST_NATION / FIRST_NATION_PARTIAL in any province (MIM-11645): sales audit expects a
                // First Nation transaction's IDs on all its SKU lines, like SLFTEN.
                if (isTaxExemptTransaction)
                {
                    string exemptProvince = GetProvince(retailEvent)?.ToUpperInvariant() ?? "";
                    string exemptProgram = retailEvent.Transaction?.TaxExemption?.Program?.Trim().ToUpperInvariant() ?? "";
                    string certificateId = retailEvent.Transaction?.TaxExemption?.CertificateId ?? "";
                    bool isBcFirstNation = exemptProvince == "BC" && exemptProgram == "FIRST_NATION";
                    bool isQcFirstNationPartial = exemptProvince == "QC" && exemptProgram == "FIRST_NATION_PARTIAL";
                    bool isMbOrSk = exemptProvince is "MB" or "SK";
                    bool isGstOnlyProvincialGov = (isMbOrSk || exemptProvince == "AB") && exemptProgram == "PROVINCIAL_GOVERNMENT";
                    bool exemptIdFromCertificate = exemptProvince != "AB" && !isGstOnlyProvincialGov;
                    bool exemptIdFromBand = exemptProvince is not ("QC" or "BC" or "MB" or "SK");
                    bool reportsCustomerName = isBcFirstNation || isQcFirstNationPartial
                        || exemptProvince is not ("QC" or "BC" or "AB" or "MB" or "SK");

                    string exemptionName = reportsCustomerName ? GetExtension(retailEvent, "x-tax-exemption-customerName") : "";
                    if (isBcFirstNation && string.IsNullOrWhiteSpace(exemptionName))
                        exemptionName = GetExtension(retailEvent, "x-tax-exemption-bandName");

                    string exemptId2 = isGstOnlyProvincialGov ? certificateId
                        : exemptIdFromBand ? GetExtension(retailEvent, "x-tax-exemption-band")
                        : "";

                    string exemptId1 = exemptIdFromCertificate ? certificateId : "";

                    bool isFirstNationProgram = exemptProgram is "FIRST_NATION" or "FIRST_NATION_PARTIAL";
                    if (exemptProvince is "QC" or "BC" or "AB" or "MB" or "SK" && !isFirstNationProgram)
                    {
                        var exemptedBuckets = (item.Taxes ?? [])
                            .Where(t => string.Equals(t.Status, "A", StringComparison.OrdinalIgnoreCase))
                            .Select(t => ClassifyTaxBucket(t, exemptProvince, false, exemptProvince == "AB"))
                            .ToHashSet();

                        if (!exemptedBuckets.Overlaps(["PQ", "BC", "MB", "SK"]))
                            exemptId1 = "";
                        if (!exemptedBuckets.Contains("FED"))
                            exemptId2 = "";
                    }

                    orderRecord.TaxExemptId1 = PadOrTruncate(exemptId1, 20);
                    orderRecord.TaxExemptId2 = PadOrTruncate(exemptId2, 20);
                    orderRecord.TaxExemptionName = PadOrTruncate(exemptionName, 35);
                }
                else
                {
                    orderRecord.TaxExemptId1 = ""; // SLFTE1
                    orderRecord.TaxExemptId2 = ""; // SLFTE2
                    orderRecord.TaxExemptionName = ""; // SLFTEN
                }

                // Required fields with fixed values - per validation spec
                orderRecord.OriginalSalesperson = "00000"; // SLFOSP - Required, must be "00000"
                // SLFOST - original store: on returns the store the original sale happened in
                // (references.originalEvent.storeId, RETURN_WITH_RECEIPT only); zeros otherwise.
                string? origEventStoreId = retailEvent.References?.OriginalEvent?.StoreId;
                orderRecord.OriginalStore = mappedTransactionTypeSLFTTP == "11" && !string.IsNullOrEmpty(origEventStoreId)
                    ? PadNumeric(origEventStoreId, 5)
                    : "00000";
                orderRecord.GroupDiscAmount = "000000000"; // SLFGDA - Required, must be "000000000"
                orderRecord.GroupDiscSign = ""; // SLFGDS - Must be empty string
                orderRecord.SalesPerson = salesPersonId; // SLFSPS

                // TACO-75: the adjustment sale leg presents like a price override. SLFORG/SLFORT is the
                // price being returned on the partner leg, SLFOVR the adjusted price (SLFSEL/SLFEXT
                // already carry it), and it references no original transaction.
                if (isAdjustmentSaleLeg)
                {
                    TransactionItem? returnLeg = adjustmentPairing.PairOf(item);
                    if (decimal.TryParse(returnLeg?.Pricing?.UnitPrice?.Value, out decimal returnedPrice) &&
                        decimal.TryParse(item.Pricing?.UnitPrice?.Value, out decimal adjustedPrice))
                    {
                        string returned = FormatCurrency(Math.Abs(returnedPrice).ToString("F2"), 9);
                        orderRecord.OriginalPrice = returned;
                        orderRecord.OriginalPriceNegativeSign = "";
                        orderRecord.OriginalRetail = returned;
                        orderRecord.OriginalRetailNegativeSign = "";
                        orderRecord.OverridePrice = FormatCurrency(Math.Abs(adjustedPrice).ToString("F2"), 9);
                        orderRecord.OverridePriceNegativeSign = "";
                        orderRecord.AdCode = Math.Abs(returnedPrice) == Math.Abs(adjustedPrice) ? "0000" : "####";
                    }

                    orderRecord.OriginalStore = "00000";
                    orderRecord.OriginalTxStore = "00000";
                    orderRecord.OriginalTxDate = "000000";
                    orderRecord.OriginalTxRegister = "000";
                    orderRecord.OriginalTxNumber = "00000";
                }

                // Discount reasons - per CSV rules
                orderRecord.GroupDiscReason = "00"; // SLFGDR - Always '00'

                // SLFRDR - Set to 'I2' when PVC = 'MAN', otherwise '00'
                string pvCodeForRdr = orderRecord.PriceVehicleCode?.Trim() ?? "";
                orderRecord.RegDiscReason = (pvCodeForRdr == "MAN") ? "I2" : "00";

                // Blank fields - per CSV rules
                orderRecord.OrderNumber = ""; // SLFORD - Always blank
                orderRecord.ProjectNumber = ""; // ASFPRO - Always blank
                orderRecord.SalesStore = 0; // ASFSST - Always blank (0)
                orderRecord.InvStore = 0; // ASFIST - Always blank (0)

                // Payment On Account override — modify only the POA-specific SLF fields per spec.
                // All other fields keep their normal mapping (e.g. SLFPVC/SLFREF from the REG:ORG feed).
                if (isPaymentOnAccount)
                {
                    orderRecord.LineType = "43";          // SLFLNT - AR payment
                    orderRecord.SKUNumber = "000000000";  // SLFSKU - 9 zeros (no SKU for POA)
                    orderRecord.AdPrice = "000000000";    // SLFADP - 9 zeros (no ad price)

                    // SLFORG and SLFOVR - payment amount from items.pricing.extendedPrice
                    if (item.Pricing?.ExtendedPrice?.Value != null)
                    {
                        var (poaAmount, poaSign) = FormatCurrencyWithSign(item.Pricing.ExtendedPrice.Value, 9);
                        orderRecord.OriginalPrice = poaAmount;          // SLFORG
                        orderRecord.OriginalPriceNegativeSign = poaSign;
                        orderRecord.OverridePrice = poaAmount;          // SLFOVR
                        orderRecord.OverridePriceNegativeSign = poaSign;
                        orderRecord.OriginalRetail = poaAmount;         // SLFORT - spec: = SLFORG
                        orderRecord.OriginalRetailNegativeSign = poaSign;
                    }
                }

                // Endless Aisle item override (CR RONA TSP Mapping Changes, MIM-7509 / MIM-8070).
                // An in-store EA payment or refund must present as a single line 42 carrying the web
                // order total, so MMS/SODA see it as an Endless Aisle order rather than merchandise.
                // The refund direction (SLFTTP/SLFQTN/SLFEXN/SLFRSN, TNFTTP/TNFAMN) needs nothing
                // here — the standard return handling already produces it.
                if (isEndlessAisleItem)
                {
                    decimal eaTotal = GetEndlessAisleTotal(item);

                    orderRecord.LineType = "42";                      // SLFLNT
                    orderRecord.SKUNumber = "000000000";              // SLFSKU - forced zeros; the
                                                                      // refund payload sends 999999999
                    orderRecord.Quantity = "000000100";               // SLFQTY - always absolute qty 1

                    // SLFORG / SLFORT / SLFSEL / SLFEXT all carry the same absolute web order total.
                    // The signs stay blank here; on a refund the return block below pins SLFEXN to "-".
                    orderRecord.OriginalPrice = FormatCurrency(eaTotal.ToString("F2"), 9);
                    orderRecord.OriginalPriceNegativeSign = "";
                    orderRecord.OriginalRetail = FormatCurrency(eaTotal.ToString("F2"), 9);   // SLFORT tracks SLFORG
                    orderRecord.OriginalRetailNegativeSign = "";
                    orderRecord.ItemSellPrice = FormatCurrency(eaTotal.ToString("F2"), 9);
                    orderRecord.SellPriceNegativeSign = "";
                    orderRecord.ExtendedValue = FormatCurrency(eaTotal.ToString("F2"), 11);
                    orderRecord.ExtendedValueNegativeSign = "";

                    // Forced REG:ORG means the line is a regular-price sale, so the override
                    // price and the ad code that flagged it go with it. SLFADP is already zeroed
                    // by the "PVCode is REG" rule above.
                    orderRecord.AdCode = "0000";                      // SLFADC - regular price
                    orderRecord.OverridePrice = "000000000";          // SLFOVR
                    orderRecord.OverridePriceNegativeSign = "";

                    orderRecord.ChargedTax1 = "N";                    // SLFTX1-4 - EA line is untaxed
                    orderRecord.ChargedTax2 = "N";
                    orderRecord.ChargedTax3 = "N";
                    orderRecord.ChargedTax4 = "N";

                    // SLFRFD = 5-digit store + rightmost 10 digits of sodaRef. That is 15 characters
                    // in a 16-character field, so it is right-padded with one space — confirmed with
                    // Rona 08/12/26 (the CR's length column was the error, not the formula).
                    string eaRef = GetItemSodaRefId(item) ?? "";
                    string eaWebNumber = eaRef.Length > 10 ? eaRef.Substring(eaRef.Length - 10) : eaRef;
                    string eaStore = PadNumeric(retailEvent.BusinessContext?.Store?.StoreId, 5) ?? "";
                    orderRecord.ReferenceDesc = PadOrTruncate(eaStore + eaWebNumber, 16);
                }

                // SODA item override — apply highlighted deviations from SODA mapping spec.
                // Only items with altIds sodaType=SODA get these overrides; other items in
                // the same transaction keep their normal mapping.
                else if (isSodaItem)
                {
                    orderRecord.LineType = "30";                  // SLFLNT
                    orderRecord.SKUNumber = "000000000";          // SLFSKU - 9 zeros
                    orderRecord.AdPrice = "000000000";            // SLFADP - 9 zeros
                    orderRecord.AdPriceNegativeSign = "";
                    orderRecord.OverridePrice = "000000000";      // SLFOVR - 9 zeros
                    orderRecord.OverridePriceNegativeSign = "";
                    orderRecord.OriginalRetail = "000000000";     // SLFORT - 9 zeros
                    orderRecord.OriginalRetailNegativeSign = "";
                    orderRecord.UPCCode = "0000000000000";        // SLFUPC - 13 zeros
                    orderRecord.ChargedTax1 = "N";                // SLFTX1-4 - always N on SODA item line
                    orderRecord.ChargedTax2 = "N";
                    orderRecord.ChargedTax3 = "N";
                    orderRecord.ChargedTax4 = "N";
                    orderRecord.ReferenceDesc = PadOrTruncate(sodaRefId, 16);  // SLFRFD - raw refid padded
                    orderRecord.ZipCode = "          ";            // SLFZIP - 10 blanks
                    orderRecord.ItemScanned = "";                  // SLFSCN - blank
                    orderRecord.PriceVehicleCode = "REG ";         // SLFPVC
                    orderRecord.PriceVehicleReference = "ORG         "; // SLFREF
                    orderRecord.ReasonCode = new string(' ', 16);  // SLFRSN - always blank on SODA orders

                    if (isSodaDeposit)
                    {
                        // SLFORG - Deposits always 9 zeros
                        orderRecord.OriginalPrice = "000000000";
                        orderRecord.OriginalPriceNegativeSign = "";
                    }
                    else
                    {
                        // Tender: SLFORG = unit price (zeros if $0)
                        if (item.Pricing?.UnitPrice?.Value != null &&
                            decimal.TryParse(item.Pricing.UnitPrice.Value, out decimal sodaUnitOrg) &&
                            sodaUnitOrg != 0)
                        {
                            var (orgAmt, orgSign) = FormatCurrencyWithSign(item.Pricing.UnitPrice.Value, 9);
                            orderRecord.OriginalPrice = orgAmt;
                            orderRecord.OriginalPriceNegativeSign = orgSign;
                        }
                        else
                        {
                            orderRecord.OriginalPrice = "000000000";
                            orderRecord.OriginalPriceNegativeSign = "";
                        }
                    }

                    // SLFSEL / SLFEXT - unit price (zeros if $0) for both Deposit and Tender
                    if (item.Pricing?.UnitPrice?.Value != null &&
                        decimal.TryParse(item.Pricing.UnitPrice.Value, out decimal sodaUnit) &&
                        sodaUnit != 0)
                    {
                        var (selAmt, selSign) = FormatCurrencyWithSign(item.Pricing.UnitPrice.Value, 9);
                        orderRecord.ItemSellPrice = selAmt;
                        orderRecord.SellPriceNegativeSign = selSign;
                        var (extAmt, extSign) = FormatCurrencyWithSign(item.Pricing.UnitPrice.Value, 11);
                        orderRecord.ExtendedValue = extAmt;
                        orderRecord.ExtendedValueNegativeSign = extSign;
                    }
                    else
                    {
                        orderRecord.ItemSellPrice = "000000000";
                        orderRecord.SellPriceNegativeSign = "";
                        orderRecord.ExtendedValue = "00000000000";
                        orderRecord.ExtendedValueNegativeSign = "";
                    }
                }

                // Web Tendering item override (MIM-10971). An in-store Web Tendering payment or
                // refund must present as line type 30 so MMS/SODA see a web-tendered order rather
                // than merchandise. Scope is deliberately narrow — the ticket changes three RIMSLF
                // fields and states everything else stays as it is, so unlike the SODA and Endless
                // Aisle branches above this one does not touch SKU, tax flags, price vehicle or
                // reason code. SLFTTP/TNFTTP (01 sale, 11 refund) and TNFFCD=PL already fall out of
                // the standard handling.
                else if (isWebTenderingItem)
                {
                    orderRecord.LineType = "30";                                  // SLFLNT

                    // SLFRFD - the tender's invoiceNumber is already the 15-digit SODA reference
                    // (5-digit store + 8-digit order + 2-digit sequence), so it pads to 16 with one
                    // trailing space rather than being composed from parts.
                    orderRecord.ReferenceDesc = PadOrTruncate(GetWebTenderingInvoiceNumber(retailEvent), 16);

                    // SLFORG - money due on a payment; always emitted, zeros when nothing is due.
                    // A refund is pinned to zeros by the ticket even though the payload carries a
                    // negative override price.
                    if (!isReturnLine &&
                        item.Pricing?.PriceOverride?.OverrideUnitPrice?.Value != null &&
                        decimal.TryParse(item.Pricing.PriceOverride.OverrideUnitPrice.Value, out decimal wtDue) &&
                        wtDue != 0)
                    {
                        var (wtAmount, wtSign) = FormatCurrencyWithSign(
                            item.Pricing.PriceOverride.OverrideUnitPrice.Value, 9);
                        orderRecord.OriginalPrice = wtAmount;
                        orderRecord.OriginalPriceNegativeSign = wtSign;
                    }
                    else
                    {
                        orderRecord.OriginalPrice = "000000000";
                        orderRecord.OriginalPriceNegativeSign = "";
                    }
                }

                // Return lines: the mapping doc pins these price fields regardless of what the
                // payload carries — the return is signalled by SLFQTN/SLFEXN, not by negative
                // prices or ad/override codes. Applies to every line of a RETURN and to the return
                // leg of an ADJUSTMENT. Applied last so no earlier price path can overwrite it.
                //   SLFADC "0000"; SLFADP/SLFOVR 9 zeros with blank signs;
                //   SLFORN/SLFOPN blank (SLFORG/SLFORT stay positive absolute values).
                if (isReturnLine)
                {
                    orderRecord.AdCode = "0000";
                    orderRecord.AdPrice = "000000000";
                    orderRecord.AdPriceNegativeSign = "";
                    orderRecord.OverridePrice = "000000000";
                    orderRecord.OverridePriceNegativeSign = "";
                    orderRecord.OriginalPriceNegativeSign = "";
                    orderRecord.OriginalRetailNegativeSign = "";
                    // SLFSLN blank on the SKU line. ORAE sign conventions differ between captures
                    // — the no-receipt return sends a negative unitPrice where the with-receipt one
                    // sends positive — so the computed sign leaked a "-" into this field on some
                    // returns and not others. The direction rides on SLFQTN/SLFEXN.
                    orderRecord.SellPriceNegativeSign = "";
                    // SLFEXN is "-" on every return line. On RETURN transactions it falls out of
                    // the negative quantity; on ADJUSTMENT return legs the quantity is positive
                    // (the negativity lives in extendedPrice, which SLFEXT does not use), so the
                    // computed sign would be blank without this.
                    orderRecord.ExtendedValueNegativeSign = "-";
                }

                // Add this OrderRecord to the item records list
                itemRecords.Add(orderRecord);



                // Generate eco fee records for this item
                if (item.Fees != null)
                {
                    // Fallback province code from item taxes jurisdiction for SLFACD
                    string fallbackFeeProvince = "";
                    if (item.Taxes != null)
                    {
                        foreach (var tax in item.Taxes)
                        {
                            if (!string.IsNullOrEmpty(tax.Jurisdiction?.Region))
                            {
                                fallbackFeeProvince = tax.Jurisdiction.Region;
                                break;
                            }
                        }
                    }

                    foreach (var fee in item.Fees)
                    {
                        // Zero means no fee. Returns carry the fee as a negative amount and must
                        // still print the 83 line (SLFTTP=11, positive amount, sign on SLFEXN).
                        if (fee.Amount == null || !decimal.TryParse(fee.Amount.Value, out decimal feeAmountDollars) || feeAmountDollars == 0) continue;

                        // fee.amount is the line total (qty 2 of SKU 241097 carries 9.00, not 4.50), so
                        // SLFSEL is the per-unit fee. MMS requires SLFEXT = SLFSEL x quantity, so SLFEXT is
                        // rebuilt from the rounded unit fee rather than copied from fee.amount (MIM-10222).
                        decimal feeQuantity = Math.Abs(item.Quantity?.Value ?? 1m);
                        decimal feeUnit = feeQuantity > 0
                            ? Math.Round(Math.Abs(feeAmountDollars) / feeQuantity, 2, MidpointRounding.AwayFromZero)
                            : Math.Abs(feeAmountDollars);
                        decimal feeExtended = feeQuantity > 0
                            ? Math.Round(feeUnit * feeQuantity, 2, MidpointRounding.AwayFromZero)
                            : Math.Abs(feeAmountDollars);
                        string feeUnitFormatted = feeUnit.ToString("F2");
                        string feeAmountFormatted = feeExtended.ToString("F2");

                        string feeAuthority = fee.Authority ?? "";
                        string feeCode = fee.Code ?? "";

                        // ADJUSTMENT: a leg's fee may omit authority/code that its partner carries
                        // (the Jul 21 QC capture omits both on the return leg), and AC3 requires the
                        // two 83 lines to be identical apart from sign fields. Fill in only what is
                        // missing — a fee that states its own value keeps it.
                        if (string.IsNullOrEmpty(feeAuthority) || string.IsNullOrEmpty(feeCode))
                        {
                            List<Fee>? partnerFees = adjustmentPairing.PairOf(item)?.Fees;
                            Fee? partnerFee = partnerFees?.FirstOrDefault(pf => pf.Type == fee.Type)
                                           ?? partnerFees?.FirstOrDefault();
                            if (partnerFee != null)
                            {
                                if (string.IsNullOrEmpty(feeAuthority)) feeAuthority = partnerFee.Authority ?? "";
                                if (string.IsNullOrEmpty(feeCode)) feeCode = partnerFee.Code ?? "";
                            }
                        }

                        // SLFACD falls back to the item's tax jurisdiction when no authority is known.
                        if (string.IsNullOrEmpty(feeAuthority)) feeAuthority = fallbackFeeProvince;

                        var feeRecord = new OrderRecord
                        {
                            TransType = mappedTransactionTypeSLFTTP,
                            LineType = "83",
                            TransDate = transactionDateTime.ToString("yyMMdd"),
                            TransTime = transactionDateTime.ToString("HHmmss"),
                            TransNumber = PadNumeric(retailEvent.BusinessContext?.Workstation?.SequenceNumber?.ToString(), 5),
                            TransSeq = "00000", // Placeholder - updated after grouping
                            RegisterID = PadNumeric(retailEvent.BusinessContext?.Workstation?.RegisterId, 3),
                            PolledStore = polledStoreInt,
                            PollCen = pollCen,
                            PollDate = pollDate,
                            CreateCen = createCen,
                            CreateDate = createDate,
                            CreateTime = createTime,
                            Status = " ",
                            SKUNumber = PadNumeric(item.Item?.Sku, 9),
                            Quantity = orderRecord.Quantity,
                            QuantityNegativeSign = orderRecord.QuantityNegativeSign,
                            OriginalPrice = "000000000",
                            OriginalPriceNegativeSign = "",
                            OverridePrice = "000000000",
                            OverridePriceNegativeSign = "",
                            OriginalRetail = "000000000",
                            OriginalRetailNegativeSign = "",
                            ItemSellPrice = FormatCurrency(feeUnitFormatted, 9),
                            SellPriceNegativeSign = "",
                            ExtendedValue = FormatCurrency(feeAmountFormatted, 11),
                            ExtendedValueNegativeSign = feeAmountDollars < 0 ? "-" : "",
                            ChargedTax1 = "N",
                            ChargedTax2 = "N",
                            ChargedTax3 = "N",
                            ChargedTax4 = "N",
                            TaxAuthCode = PadOrTruncate(feeAuthority, 6),
                            TaxRateCode = PadOrTruncate(feeCode, 6),
                            CustomerName = "",
                            CustomerNumber = "",
                            ZipCode = "         0",
                            Clerk = PadNumeric(retailEvent.BusinessContext?.Workstation?.RegisterId, 5),
                            EmployeeCardNumber = 0,
                            UPCCode = "0000000000000",
                            EReceiptEmail = "",
                            ReasonCode = "",
                            TaxExemptId1 = "",
                            TaxExemptId2 = "",
                            TaxExemptionName = "",
                            AdCode = "0000",
                            AdPrice = "000000000",
                            AdPriceNegativeSign = "",
                            PriceVehicleCode = "",
                            PriceVehicleReference = "",
                            ReferenceCode = "",
                            ReferenceDesc = "",
                            OriginalSalesperson = "00000",
                            OriginalStore = "00000",
                            OriginalTxStore = "00000",
                            OriginalTxDate = "000000",
                            OriginalTxRegister = "000",
                            OriginalTxNumber = "00000",
                            GroupDiscAmount = "000000000",
                            GroupDiscSign = "",
                            SalesPerson = salesPersonId,
                            DiscountAmount = "000000000",
                            DiscountType = "",
                            DiscountAmountNegativeSign = "",
                            GroupDiscReason = "00",
                            RegDiscReason = "00",
                            OrderNumber = "",
                            ProjectNumber = "",
                            SalesStore = 0,
                            InvStore = 0,
                            ItemScanned = "N"
                        };
                        itemRecords.Add(feeRecord);
                    }
                }
            }

            // Reorder: EPP items (identifier="9") go right after their parent SKU using parentLineId
            // Each transaction item may have multiple records (item + eco fees), tracked as ranges
            List<OrderRecord> reorderedRecords = new List<OrderRecord>();
            HashSet<int> placedRanges = new HashSet<int>(); // tracks placed transaction item indices

            // Build record ranges per transaction item: itemRangeStart[txIdx] and itemRangeCount[txIdx]
            // Each range includes the item record plus any eco fee records that follow it
            List<int> itemRangeStart = new List<int>();
            List<int> itemRangeCount = new List<int>();
            if (retailEvent.Transaction?.Items != null)
            {
                int recIdx = 0;
                for (int txIdx = 0; txIdx < retailEvent.Transaction.Items.Count; txIdx++)
                {
                    itemRangeStart.Add(recIdx);
                    var txItem = retailEvent.Transaction.Items[txIdx];
                    int count = 1; // the item record itself
                    // Count eco fee records for this item. MUST mirror the emission predicate in the
                    // fee loop above (non-zero, negative allowed on returns) — if these disagree the
                    // ranges shift and the reorder drops or duplicates records.
                    if (txItem.Fees != null)
                    {
                        foreach (var fee in txItem.Fees)
                        {
                            if (fee.Amount != null && decimal.TryParse(fee.Amount.Value, out decimal amt) && amt != 0)
                                count++;
                        }
                    }
                    itemRangeCount.Add(count);
                    recIdx += count;
                }
            }

            // Build a map of parentLineId -> list of transaction item indices for EPP items
            Dictionary<string, List<int>> eppChildMap = new Dictionary<string, List<int>>();
            if (retailEvent.Transaction?.Items != null)
            {
                for (int txIdx = 0; txIdx < retailEvent.Transaction.Items.Count; txIdx++)
                {
                    var txItem = retailEvent.Transaction.Items[txIdx];
                    string? covId = GetEPPCoverageIdentifier(txItem);
                    // An adjustment sale leg's parentLineId points at its own return leg, not at a
                    // covered SKU. Treating it as an EPP child would nest the pair inside itself and
                    // emit item/item/fee/fee instead of item/fee/item/fee.
                    if (covId == "9" && !string.IsNullOrEmpty(txItem.ParentLineId) &&
                        !adjustmentPairing.IsSaleLeg(txItem))
                    {
                        if (!eppChildMap.ContainsKey(txItem.ParentLineId))
                            eppChildMap[txItem.ParentLineId] = new List<int>();
                        eppChildMap[txItem.ParentLineId].Add(txIdx);
                    }
                }
            }

            // Helper to place all records in a transaction item's range (item + eco fees as a block)
            void PlaceRange(int txIdx)
            {
                if (placedRanges.Contains(txIdx)) return;
                placedRanges.Add(txIdx);
                int start = itemRangeStart[txIdx];
                int count = itemRangeCount[txIdx];
                for (int i = start; i < start + count && i < itemRecords.Count; i++)
                    reorderedRecords.Add(itemRecords[i]);
            }

            // Helper to place only the item record (index 0 of range), leaving eco fees for later
            void PlaceItemRecord(int txIdx)
            {
                reorderedRecords.Add(itemRecords[itemRangeStart[txIdx]]);
            }

            // Helper to place only the eco fee records (indices 1+ of range) and mark the range as placed
            void PlaceEcoFeeRecords(int txIdx)
            {
                placedRanges.Add(txIdx);
                int start = itemRangeStart[txIdx];
                int count = itemRangeCount[txIdx];
                for (int i = start + 1; i < start + count && i < itemRecords.Count; i++)
                    reorderedRecords.Add(itemRecords[i]);
            }

            // Build ordered list
            if (retailEvent.Transaction?.Items != null)
            {
                for (int txIdx = 0; txIdx < retailEvent.Transaction.Items.Count; txIdx++)
                {
                    if (placedRanges.Contains(txIdx)) continue;

                    var txItem = retailEvent.Transaction.Items[txIdx];
                    string? covId = GetEPPCoverageIdentifier(txItem);

                    // Skip EPP-9 items here - they'll be inserted after their parent via eppChildMap
                    if (covId == "9" && !string.IsNullOrEmpty(txItem.ParentLineId))
                        continue;

                    bool hasEppChildren = !string.IsNullOrEmpty(txItem.LineId) && eppChildMap.ContainsKey(txItem.LineId);

                    if (hasEppChildren)
                    {
                        // Required order: SKU line → EPP line → Eco fee line
                        // 1. Place parent SKU item record only
                        PlaceItemRecord(txIdx);
                        // 2. Place each EPP child item record only
                        foreach (int eppTxIdx in eppChildMap[txItem.LineId!])
                            PlaceItemRecord(eppTxIdx);
                        // 3. Place parent SKU eco fees
                        PlaceEcoFeeRecords(txIdx);
                        // 4. Place EPP child eco fees
                        foreach (int eppTxIdx in eppChildMap[txItem.LineId!])
                            PlaceEcoFeeRecords(eppTxIdx);
                    }
                    else
                    {
                        // No EPP children - place item and eco fees as a standard block
                        PlaceRange(txIdx);
                    }
                }
            }

            // Add any remaining records that weren't placed
            for (int txIdx = 0; txIdx < itemRangeStart.Count; txIdx++)
                PlaceRange(txIdx);

            itemRecords = reorderedRecords;

            // Determine if this is an Ontario transaction
            string? province = GetProvince(retailEvent);
            bool isOntario = province?.ToUpper() == "ON" || province?.ToUpper() == "ONTARIO";
            bool isGstPstProvince = province?.ToUpper() is "BC" or "MB" or "SK" or "QC";
            bool isGstOnlyProvince = province?.ToUpper() is "AB";
            // Events without businessContext.store.taxArea leave the province unknown. When every
            // tax still names its own jurisdiction, the bucketed path below classifies each tax by
            // that jurisdiction alone, so use it rather than the per-item path, which summed a QC
            // item's GST and QST into one line and defaulted it to XH.
            bool taxesCarryJurisdiction = province == null && AllTaxesHaveKnownJurisdiction(retailEvent);

            // For Ontario: Create up to TWO tax records:
            //   - HON (13% HST) - accumulated sum of all HST taxes
            //   - HON1 (5% GST/Partial HST) - accumulated sum of all non-HST taxes
            // For GST+PST/QST provinces (BC, MB, SK, QC): Create up to TWO consolidated tax records:
            //   - Federal GST (FED -> XG) - accumulated sum of all federal taxes across all items
            //   - Provincial PST/QST (BC/MB/SK/PQ -> XR/XM/XS/XQ) - accumulated sum of all provincial taxes
            // For GST-only provinces (AB): Create ONE consolidated tax record:
            //   - Federal GST (FED -> XG) - accumulated sum of all taxes across all items
            //   - No tax line if tax total is zero
            // For other provinces: Create per-item tax records
            if (isOntario || isGstPstProvince || isGstOnlyProvince || taxesCarryJurisdiction)
            {
                // Aggregate every item tax into a bucket keyed by the TAX'S OWN jurisdiction, not
                // the store province. Cross-region transactions (e.g. an ON-store price adjustment
                // refunding a QC purchase) carry taxes from more than one province, and each must
                // print under its own authority and line type — the store-province bucketing
                // previously mislabelled a QC return's FED/PQ taxes as HON1/XI at an ON store.
                // Taxes with no usable region fall back to the store province's historical
                // heuristics, so same-region behaviour is unchanged.
                var bucketTotals = new Dictionary<string, decimal>();
                var bucketTaxCodes = new Dictionary<string, string>();

                foreach (var item in retailEvent.Transaction?.Items ?? new List<TransactionItem>())
                {
                    if (item.Taxes == null) continue;
                    foreach (var tax in item.Taxes)
                    {
                        if (tax.TaxAmount?.Value == null || !decimal.TryParse(tax.TaxAmount.Value, out decimal taxAmount))
                            continue;

                        string bucket = ClassifyTaxBucket(tax, province, isOntario, isGstOnlyProvince);
                        bucketTotals[bucket] = bucketTotals.GetValueOrDefault(bucket) + taxAmount;
                        if (!bucketTaxCodes.ContainsKey(bucket) && !string.IsNullOrEmpty(tax.TaxCode))
                            bucketTaxCodes[bucket] = tax.TaxCode;
                    }
                }

                // One aggregate record per authority; captures the surrounding mapping locals.
                OrderRecord CreateAggregateTaxRecord(string authCode, decimal total, string taxCode) => new OrderRecord
                {
                    TransType = mappedTransactionTypeSLFTTP,
                    LineType = MapTaxAuthToLineType(authCode),
                    TransDate = transactionDateTime.ToString("yyMMdd"),
                    TransTime = transactionDateTime.ToString("HHmmss"),
                    TransNumber = PadNumeric(retailEvent.BusinessContext?.Workstation?.SequenceNumber?.ToString(), 5),
                    TransSeq = "00000",
                    RegisterID = PadNumeric(retailEvent.BusinessContext?.Workstation?.RegisterId, 3),
                    PolledStore = polledStoreInt,
                    PollCen = pollCen,
                    PollDate = pollDate,
                    CreateCen = createCen,
                    CreateDate = createDate,
                    CreateTime = createTime,
                    Status = " ",
                    ChargedTax1 = "N",
                    ChargedTax2 = "N",
                    ChargedTax3 = "N",
                    ChargedTax4 = "N",
                    TaxAuthCode = PadOrTruncate(authCode, 6),
                    TaxRateCode = PadOrTruncate(!string.IsNullOrEmpty(taxCode) ? taxCode : lastComputedTaxRateCode, 6),
                    ExtendedValue = FormatCurrency(Math.Abs(total).ToString("F2"), 11),
                    ExtendedValueNegativeSign = total < 0 ? "-" : "",
                    ItemSellPrice = FormatCurrency(Math.Abs(total).ToString("F2"), 9),
                    SellPriceNegativeSign = "", // SLFSLN always blank on tax lines; the sign rides on SLFEXN
                    SKUNumber = "000000000",
                    Quantity = "000000100",
                    // SLFQTN is blank on every tax line, returns included: a tax line has no
                    // quantity to sign (SLFQTY is the constant 000000100). The direction rides on
                    // SLFEXN. ADJUSTMENT and SALE already printed blank here; RETURN did not.
                    QuantityNegativeSign = "",
                    OriginalPrice = "000000000",
                    OriginalPriceNegativeSign = "",
                    OverridePrice = "000000000",
                    OverridePriceNegativeSign = "",
                    OriginalRetail = "000000000",
                    OriginalRetailNegativeSign = "",
                    ReferenceCode = "",
                    ReferenceDesc = "",
                    // Tax lines carry no original-transaction reference on sales or returns
                    // (mapping doc: always zeros on tax lines); VOIDs keep the current-event values.
                    OriginalTxStore = mappedTransactionTypeSLFTTP == "87" || mappedTransactionTypeSLFTTP == "88" ? origTxStore : "00000",
                    OriginalTxDate = mappedTransactionTypeSLFTTP == "87" || mappedTransactionTypeSLFTTP == "88" ? origTxDate : "000000",
                    OriginalTxRegister = mappedTransactionTypeSLFTTP == "87" || mappedTransactionTypeSLFTTP == "88" ? origTxRegister : "000",
                    OriginalTxNumber = mappedTransactionTypeSLFTTP == "87" || mappedTransactionTypeSLFTTP == "88" ? origTxNumber : "00000",
                    CustomerName = "",
                    CustomerNumber = "",
                    ZipCode = "         0",
                    Clerk = PadNumeric(retailEvent.BusinessContext?.Workstation?.RegisterId, 5),
                    EmployeeCardNumber = 0,
                    UPCCode = "0000000000000",
                    EReceiptEmail = "",
                    ReasonCode = "",
                    TaxExemptId1 = "",
                    TaxExemptId2 = "",
                    TaxExemptionName = "",
                    AdCode = "0000",
                    AdPrice = "000000000",
                    AdPriceNegativeSign = "",
                    PriceVehicleCode = "",
                    PriceVehicleReference = "",
                    OriginalSalesperson = "00000",
                    OriginalStore = "00000",
                    GroupDiscAmount = "000000000",
                    GroupDiscSign = "",
                    SalesPerson = salesPersonId,
                    DiscountAmount = "000000000",
                    DiscountType = "",
                    DiscountAmountNegativeSign = "",
                    GroupDiscReason = "00",
                    RegDiscReason = "00",
                    OrderNumber = "",
                    ProjectNumber = "",
                    SalesStore = 0,
                    InvStore = 0,
                    ItemScanned = ""
                };

                // Canonical emission order keeps existing outputs stable: ON emits XH then XI,
                // GST+PST provinces emit the federal line before the provincial one.
                string[] bucketOrder = { "HON", "HON1", "FED", "PQ", "BC", "MB", "SK", "HNB", "HNF", "HNS", "HPE" };
                foreach (string bucket in bucketOrder)
                {
                    if (bucketTotals.TryGetValue(bucket, out decimal total) && total != 0)
                        taxRecords.Add(CreateAggregateTaxRecord(bucket, total, bucketTaxCodes.GetValueOrDefault(bucket, "")));
                }
            }
            else
            {
                // Other provinces: Create per-item tax records (original logic)
                foreach (var item in retailEvent.Transaction?.Items ?? new List<TransactionItem>())
                {
                    if (item.Taxes != null)
                    {
                        // Calculate total tax for this item
                        decimal itemTaxTotal = 0;
                        foreach (var tax in item.Taxes)
                        {
                            if (tax.TaxAmount?.Value != null && decimal.TryParse(tax.TaxAmount.Value, out decimal taxAmount))
                            {
                                itemTaxTotal += taxAmount;
                            }
                        }

                        // Only create tax line if there's a non-zero tax amount
                        if (itemTaxTotal != 0)
                        {
                            string taxAuthority = DetermineTaxAuthority(retailEvent, itemTaxTotal);
                            string taxLineType = MapTaxAuthToLineType(taxAuthority);

                            // SLFACD - from taxes.jurisdiction.region for tax records
                            string itemTaxAuthCode = "";
                            foreach (var tax in item.Taxes)
                            {
                                if (!string.IsNullOrEmpty(tax.Jurisdiction?.Region))
                                {
                                    itemTaxAuthCode = PadOrTruncate(tax.Jurisdiction.Region, 6) ?? "";
                                    break;
                                }
                            }

                            var taxRecord = new OrderRecord
                            {
                                // Same transaction identifiers as parent item
                                TransType = mappedTransactionTypeSLFTTP,
                                LineType = taxLineType, // SLFLNT from TBLFLD TAXTXC mapping
                                TransDate = transactionDateTime.ToString("yyMMdd"), // SLFTDT - Use timezone-adjusted date
                                TransTime = transactionDateTime.ToString("HHmmss"), // SLFTTM - Use timezone-adjusted time
                                TransNumber = PadNumeric(retailEvent.BusinessContext?.Workstation?.SequenceNumber?.ToString(), 5),
                                TransSeq = "00000", // Placeholder - will be updated after grouping
                                RegisterID = PadNumeric(retailEvent.BusinessContext?.Workstation?.RegisterId, 3),

                                // Store Information
                                PolledStore = polledStoreInt,
                                PollCen = pollCen,
                                PollDate = pollDate,
                                CreateCen = createCen,
                                CreateDate = createDate,
                                CreateTime = createTime,
                                Status = " ",

                                // Tax-specific fields - all tax flags set to N per spec
                                ChargedTax1 = "N",
                                ChargedTax2 = "N",
                                ChargedTax3 = "N",
                                ChargedTax4 = "N",

                                TaxAuthCode = itemTaxAuthCode, // SLFACD from taxes.jurisdiction.region
                                TaxRateCode = lastComputedTaxRateCode, // SLFTCD - Use computed TaxRateCode from order record

                                // Tax amount in ExtendedValue and ItemSellPrice
                                ExtendedValue = FormatCurrency(Math.Abs(itemTaxTotal).ToString("F2"), 11),
                                ExtendedValueNegativeSign = itemTaxTotal < 0 ? "-" : "",
                                ItemSellPrice = FormatCurrency(Math.Abs(itemTaxTotal).ToString("F2"), 9),
                                SellPriceNegativeSign = "", // SLFSLN always blank on tax lines; the sign rides on SLFEXN

                                // Blank fields for tax line
                                SKUNumber = "000000000", // Placeholder SKU for tax line (9 zeros per validation)
                                Quantity = "000000100", // Tax quantity = 1.00 (1 * 100 in cents format)
                                // SLFQTN is blank on every tax line, returns included: a tax line has no
                    // quantity to sign (SLFQTY is the constant 000000100). The direction rides on
                    // SLFEXN. ADJUSTMENT and SALE already printed blank here; RETURN did not.
                    QuantityNegativeSign = "",
                                OriginalPrice = "000000000", // SLFORG - 9 zeros for tax record
                                OriginalPriceNegativeSign = "",
                                OverridePrice = "000000000", // SLFOVR - 9 zeros when no override
                                OverridePriceNegativeSign = "", // SLFOVN - Empty string
                                OriginalRetail = "000000000", // SLFORT - 9 zeros for tax record
                                OriginalRetailNegativeSign = "",
                                ReferenceCode = "", // SLFRFC - Always empty string
                                ReferenceDesc = "", // SLFRFD - Always empty string

                                // SLFOTS, SLFOTD, SLFOTR, SLFOTT - Set based on transaction type
                                // Tax lines carry no original-transaction reference on sales or returns
                                // (mapping doc: always zeros on tax lines); VOIDs keep the current-event values.
                                OriginalTxStore = mappedTransactionTypeSLFTTP == "87" || mappedTransactionTypeSLFTTP == "88" ? origTxStore : "00000",
                                OriginalTxDate = mappedTransactionTypeSLFTTP == "87" || mappedTransactionTypeSLFTTP == "88" ? origTxDate : "000000",
                                OriginalTxRegister = mappedTransactionTypeSLFTTP == "87" || mappedTransactionTypeSLFTTP == "88" ? origTxRegister : "000",
                                OriginalTxNumber = mappedTransactionTypeSLFTTP == "87" || mappedTransactionTypeSLFTTP == "88" ? origTxNumber : "00000",

                                CustomerName = "",
                                CustomerNumber = "",
                                ZipCode = "         0", // SLFZIP - 9 spaces + 0 for tax records
                                Clerk = PadNumeric(retailEvent.BusinessContext?.Workstation?.RegisterId, 5),
                                EmployeeCardNumber = 0,
                                UPCCode = "0000000000000", // SLFUPC - 13 zeros
                                EReceiptEmail = "",
                                ReasonCode = "",
                                TaxExemptId1 = "", // SLFTE1 - Always empty
                                TaxExemptId2 = "", // SLFTE2 - Always empty
                                TaxExemptionName = "", // SLFTEN - Always empty
                                AdCode = "0000", // SLFADC - Always "0000" for tax records
                                AdPrice = "000000000", // SLFADP - Always "000000000" for tax records
                                AdPriceNegativeSign = "", // SLFADN - Empty string for tax records
                                PriceVehicleCode = "", // SLFPVC - Empty string for tax records
                                PriceVehicleReference = "", // SLFREF - Empty string for tax records

                                // Required fields with fixed values - per validation spec
                                OriginalSalesperson = "00000", // SLFOSP - Required
                                OriginalStore = "00000", // SLFOST - Required
                                GroupDiscAmount = "000000000", // SLFGDA - Required
                                GroupDiscSign = "", // SLFGDS - Empty string
                                SalesPerson = salesPersonId, // SLFSPS
                                DiscountAmount = "000000000", // SLFDSA - Must be "000000000"
                                DiscountType = "", // SLFDST - Empty string
                                DiscountAmountNegativeSign = "", // SLFDSN - Empty string

                                GroupDiscReason = "00",
                                RegDiscReason = "00",
                                OrderNumber = "",
                                ProjectNumber = "",
                                SalesStore = 0,
                                InvStore = 0,
                                ItemScanned = "" // SLFSCN - Always blank for tax records
                            };

                            taxRecords.Add(taxRecord);
                        }
                    }
                }
            }
        }

            // Group records: Add all item records first, then all tax records
            // Update sequence numbers after grouping
            int sequence = 1;

            foreach (var itemRecord in itemRecords)
            {
                itemRecord.TransSeq = sequence.ToString().PadLeft(5, '0');
                recordSet.OrderRecords.Add(itemRecord);
                sequence++;
            }

            foreach (var taxRecord in taxRecords)
            {
                taxRecord.TransSeq = sequence.ToString().PadLeft(5, '0');
                recordSet.OrderRecords.Add(taxRecord);
                sequence++;
            }

            if (isVoidPayment)
            {
                // Overrides any SODA / Endless Aisle / Web Tendering reference: the ticket puts the
                // marker on every line of the transaction.
                string? voidPaymentRef = PadOrTruncate("void payment", 16);
                foreach (var orderRecord in recordSet.OrderRecords)
                {
                    orderRecord.ReferenceDesc = voidPaymentRef;
                }
                SimpleLogger.LogInfo("Void payment return: SLFRFD set to 'void payment' on every RIMSLF line");
            }

            // Map ALL tenders - create TenderRecord(s) per tender
            // For CASH tenders: up to 3 records (CA amount, ZZ changeDue, PR cashRounding)
            // For non-CASH tenders: 1 record per tender
            if (retailEvent.Transaction?.Tenders != null && retailEvent.Transaction.Tenders.Count > 0)
            {
                bool cashChangeProcessed = false; // ZZ/PR records created only once per transaction

                foreach (var tender in retailEvent.Transaction.Tenders)
                {
                    // Line 1: Main tender record (all tender types)
                    var tenderRecord = CreateBaseTenderRecord(
                        transactionDateTime, mappedTransactionTypeSLFTTP, retailEvent,
                        polledStoreInt, pollCen, pollDate, createCen, createDate, createTime);

                    // TNFFCD - Fund code: Use TenderId directly from incoming ORAE data,
                    // unless tenderId requires a mapped fund code (e.g. EXTENDED → LC)
                    if (tender.TenderId?.ToUpper() == "EXTENDED")
                        tenderRecord.FundCode = "LC";
                    else
                        tenderRecord.FundCode = tender.TenderId ?? "";

                    // TNFRDS - For EXTERNAL method (LC fund code), populate from
                    // tender.externalRefs.acquirerTransactionId (right-padded to 16 chars).
                    if (tender.Method?.ToUpper() == "EXTERNAL" &&
                        !string.IsNullOrEmpty(tender.ExternalRefs?.AcquirerTransactionId))
                    {
                        tenderRecord.ReferenceDesc = PadOrTruncate(
                            tender.ExternalRefs.AcquirerTransactionId, 16);
                    }

                    // Tender amount with sign
                    if (tender.Amount?.Value != null)
                    {
                        var (amount, sign) = FormatCurrencyWithSign(tender.Amount.Value, 11);
                        tenderRecord.Amount = amount;
                        tenderRecord.AmountNegativeSign = sign;
                    }

                    // Card/Payment fields - only populate for non-cash tenders
                    // Cash tenders may include a card object (e.g. responseCode) but should not populate card fields
                    if (tender.Card != null && tender.Method?.ToUpper() != "CASH")
                    {
                        string cardNumber = tender.Card.Last4 ?? "";
                        tenderRecord.CreditCardNumber = cardNumber.PadLeft(19, '*');

                        // Flexiti (FX): use last 6 digits of auth code; others: use first 6
                        string authCode = tender.Card.AuthCode ?? "";
                        if (tender.TenderId?.ToUpper() == "FX" && authCode.Length > 6)
                            authCode = authCode.Substring(authCode.Length - 6);
                        tenderRecord.AuthNumber = PadOrTruncate(authCode, 6);

                        tenderRecord.MagStripeFlag = PadOrTruncate(tender.Card.Emv?.Tags?.MagStrip ?? " ", 1);
                    }

                    if (isVoidGiftCard)
                    {
                        tenderRecord.TransactionType = "11";
                        tenderRecord.AuthNumber = AuthNumberFromAmount(tenderRecord.Amount);
                    }

                    recordSet.TenderRecords.Add(tenderRecord);

                    // For CASH tenders: create additional CA (changeDue) and PR (cashRounding) records
                    if (tender.Method?.ToUpper() == "CASH" && !cashChangeProcessed)
                    {
                        cashChangeProcessed = true;

                        // Line 2: CA - Change returned (from transaction.totals.changeDue)
                        // Sign rule: If change is returned then always "-"
                        var changeDue = retailEvent.Transaction?.Totals?.ChangeDue;
                        if (changeDue?.Value != null && !IsZeroOrEmpty(changeDue.Value))
                        {
                            var changeRecord = CreateBaseTenderRecord(
                                transactionDateTime, mappedTransactionTypeSLFTTP, retailEvent,
                                polledStoreInt, pollCen, pollDate, createCen, createDate, createTime);
                            changeRecord.FundCode = "CA";

                            var (changeAmount, _) = FormatCurrencyWithSign(changeDue.Value, 11);
                            changeRecord.Amount = changeAmount;
                            changeRecord.AmountNegativeSign = "-"; // Always negative for change returned

                            recordSet.TenderRecords.Add(changeRecord);
                        }

                        // Line 3: PR - Penny rounding (from transaction.totals.cashRounding)
                        // Sign rule: INVERTED - ORAE positive → "-", ORAE negative → blank
                        var cashRounding = retailEvent.Transaction?.Totals?.CashRounding;
                        if (cashRounding?.Value != null && !IsZeroOrEmpty(cashRounding.Value))
                        {
                            var prRecord = CreateBaseTenderRecord(
                                transactionDateTime, mappedTransactionTypeSLFTTP, retailEvent,
                                polledStoreInt, pollCen, pollDate, createCen, createDate, createTime);
                            prRecord.FundCode = "PR";

                            var (prAmount, prSign) = FormatCurrencyWithSign(cashRounding.Value, 11);
                            prRecord.Amount = prAmount;
                            // Invert sign: ORAE positive → "-", ORAE negative → blank
                            prRecord.AmountNegativeSign = (prSign == "-") ? "" : "-";

                            recordSet.TenderRecords.Add(prRecord);
                        }
                    }
                }
            }
            else if (retailEvent.Transaction?.Totals?.Net?.Value != null)
            {
                // Fallback: create one tender record with net total if no tenders array
                var tenderRecord = CreateBaseTenderRecord(
                    transactionDateTime, mappedTransactionTypeSLFTTP, retailEvent,
                    polledStoreInt, pollCen, pollDate, createCen, createDate, createTime);
                tenderRecord.FundCode = "CA"; // Default cash

                var (amount, sign) = FormatCurrencyWithSign(retailEvent.Transaction.Totals.Net.Value, 11);
                tenderRecord.Amount = amount;
                tenderRecord.AmountNegativeSign = sign;

                recordSet.TenderRecords.Add(tenderRecord);
            }

            // ── GC Activation: add PP and PC tender lines per decision matrix ──
            // PP (promo GC value) appears only when a Promo GC is activated
            // PC (activation) appears for every transaction containing any GC activation
            if (HasGiftCardActivation(retailEvent))
            {
                // PP line — Promo GC value (only if promo GC activations exist)
                if (HasPromoGiftCardActivation(retailEvent))
                {
                    decimal promoTotal = GetPromoGiftCardTotal(retailEvent);
                    var ppRecord = CreateBaseTenderRecord(
                        transactionDateTime, mappedTransactionTypeSLFTTP, retailEvent,
                        polledStoreInt, pollCen, pollDate, createCen, createDate, createTime);
                    ppRecord.FundCode = "PP";
                    var (ppAmount, ppSign) = FormatCurrencyWithSign(promoTotal.ToString("F2"), 11);
                    ppRecord.Amount = ppAmount;
                    ppRecord.AmountNegativeSign = ppSign;
                    // TNFCCD (card number) stays blank on the PP line (base default = 19 spaces).
                    ppRecord.MagStripeFlag = "S";
                    recordSet.TenderRecords.Add(ppRecord);
                    SimpleLogger.LogInfo($"  ✓ GC Activation TNF line added (TNFFCD=PP) amount={promoTotal:F2}");
                }

                // PC line — one per GC activation, in item order. A cart can activate several cards
                // (regular, promo, or a mix), and each card is its own activation event downstream.
                // Amount is always zero (activation, not a payment); AuthNumber and ReferenceDesc
                // carry that card's unit price so downstream systems know the loaded value.
                foreach (var gcItem in GetGiftCardActivations(retailEvent))
                {
                    decimal activationOriginalUnitPrice = GetGiftCardOriginalUnitPrice(gcItem);
                    var pcRecord = CreateBaseTenderRecord(
                        transactionDateTime, mappedTransactionTypeSLFTTP, retailEvent,
                        polledStoreInt, pollCen, pollDate, createCen, createDate, createTime);
                    pcRecord.FundCode = "PC";
                    pcRecord.Amount = "00000000000";
                    pcRecord.AmountNegativeSign = "";
                    pcRecord.CreditCardNumber = PadOrTruncate(GetGiftCardToken(gcItem), 19);

                    // AuthNumber (TNFAUT) = original unit price (loaded value) in cents, zero-padded to 6 digits
                    long authCents = (long)Math.Round(Math.Abs(activationOriginalUnitPrice) * 100, MidpointRounding.AwayFromZero);
                    if (authCents > 999999)
                    {
                        // TNFAUT is a fixed 6 digits, so it cannot represent an activation of
                        // $10,000.00 or more. Clamping keeps the rest of the transaction publishable
                        // (an over-long value fails validation and the subscriber ACKs and DROPS the
                        // message), but the emitted value is deliberately wrong — hence Error level.
                        SimpleLogger.LogError(
                            $"✗ TNFAUT overflow: gift card activation {activationOriginalUnitPrice:F2} exceeds the 6-digit field; clamping to 9999.99");
                        authCents = 999999;
                    }
                    pcRecord.AuthNumber = authCents.ToString().PadLeft(6, '0');

                    // ReferenceDesc (TNFRDS) = dollar amount zero-padded to 14 chars + " A" (16 chars total).
                    // The trailing "A" is a constant activation marker for every GC activation, whether or
                    // not the item carries an x-giftcard-activation attribute.
                    string refDollars = Math.Abs(activationOriginalUnitPrice).ToString("F2");
                    pcRecord.ReferenceDesc = refDollars.PadLeft(14, '0') + " A";

                    // TNFMSR — constant "S" for every GC activation PC line.
                    pcRecord.MagStripeFlag = "S";

                    recordSet.TenderRecords.Add(pcRecord);
                    SimpleLogger.LogInfo($"  ✓ GC Activation TNF line added (TNFFCD=PC) sku={gcItem.Item?.Sku} originalUnitPrice={activationOriginalUnitPrice:F2}");
                }
            }

            // Update all tender record sequences (continuing from last OrderRecord sequence)
            foreach (var tenderRecord in recordSet.TenderRecords)
            {
                tenderRecord.TransactionSeq = sequence.ToString().PadLeft(5, '0');
                sequence++;
            }

            return recordSet;
        }

        // Apply timezone adjustment using IANA timeZone from ORAE store data.
        // Falls back to legacy store-ID heuristic when timeZone is absent.
        private DateTime ApplyTimezoneAdjustment(DateTime occurredAt, string? timeZone, string? storeId)
        {
            // Prefer IANA timezone from ORAE payload (e.g. "America/Toronto")
            if (!string.IsNullOrEmpty(timeZone))
            {
                try
                {
                    var tz = TimeZoneInfo.FindSystemTimeZoneById(timeZone);
                    // occurredAt is UTC — convert to the store's local time (handles DST automatically)
                    return TimeZoneInfo.ConvertTimeFromUtc(
                        DateTime.SpecifyKind(occurredAt, DateTimeKind.Utc), tz);
                }
                catch (TimeZoneNotFoundException)
                {
                    SimpleLogger.LogWarning($"⚠ ApplyTimezoneAdjustment: unrecognised timeZone '{timeZone}', falling back to store ID heuristic");
                }
                catch (InvalidTimeZoneException)
                {
                    SimpleLogger.LogWarning($"⚠ ApplyTimezoneAdjustment: invalid timeZone data '{timeZone}', falling back to store ID heuristic");
                }
            }

            // Legacy fallback: fixed offset based on store ID ranges
            if (string.IsNullOrEmpty(storeId))
            {
                return occurredAt.AddHours(-5); // Default to eastern
            }

            bool isWesternRegion = IsWesternRegionStore(storeId);
            int hoursOffset = isWesternRegion ? -8 : -5;
            return occurredAt.AddHours(hoursOffset);
        }

        // Check if transaction has employee discount
        // Employee discounts are indicated by priceVehicle containing "EMP"
        private bool HasEmployeeDiscount(RetailEvent retailEvent)
        {
            if (retailEvent.Transaction?.Items != null)
            {
                foreach (var item in retailEvent.Transaction.Items)
                {
                    // Check if priceVehicle contains "EMP" (case-insensitive)
                    if (!string.IsNullOrEmpty(item.Pricing?.PriceVehicle) &&
                        item.Pricing.PriceVehicle.ToUpperInvariant().Contains("EMP"))
                    {
                        return true;
                    }
                }
            }
            return false;
        }

        // Check if transaction is a Payment On Account (POA):
        // order.externalIds[] contains system "TACTILL" with id "PAYMENT_ON_ACCOUNT_ORDER".
        private bool IsPaymentOnAccount(RetailEvent retailEvent)
        {
            return retailEvent.Order?.ExternalIds?.Any(e =>
                string.Equals(e.System, "TACTILL", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(e.Id, "PAYMENT_ON_ACCOUNT_ORDER", StringComparison.OrdinalIgnoreCase)) ?? false;
        }

        // A RETURN, or the return leg of an exchange (MIM-11664), which maps identically.
        private static bool IsReturnTransactionType(string? transactionType) =>
            transactionType is "RETURN" or "EXCHANGE";

        // Either leg of an exchange: order.externalIds[] contains system "TACTILL" with id "EXCHANGE".
        private bool IsExchangeOrder(RetailEvent retailEvent)
        {
            return retailEvent.Order?.ExternalIds?.Any(e =>
                string.Equals(e.System, "TACTILL", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(e.Id, "EXCHANGE", StringComparison.OrdinalIgnoreCase)) ?? false;
        }

        // references.correlationIds[] entry with system "MMS": on an exchange leg, the other leg's ID.
        private static string? GetMmsCorrelationId(RetailEvent retailEvent)
        {
            return retailEvent.References?.CorrelationIds?
                .FirstOrDefault(c => string.Equals(c.System, "MMS", StringComparison.OrdinalIgnoreCase))?
                .Id?.Trim();
        }

        // Check if transaction is a void gift card:
        // order.externalIds[] contains system "TACTILL" with id "VOID_GC_ORDER".
        private bool IsVoidGiftCard(RetailEvent retailEvent)
        {
            return retailEvent.Order?.ExternalIds?.Any(e =>
                string.Equals(e.System, "TACTILL", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(e.Id, "VOID_GC_ORDER", StringComparison.OrdinalIgnoreCase)) ?? false;
        }

        // Void payment (MIM-11904): order.externalIds[] contains system "TACTILL" with id "VOID PAYMENT".
        private static bool IsVoidPayment(RetailEvent retailEvent)
        {
            return retailEvent.Order?.ExternalIds?.Any(e =>
                string.Equals(e.System, "TACTILL", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(e.Id, "VOID PAYMENT", StringComparison.OrdinalIgnoreCase)) ?? false;
        }

        // TNFAUT = the line's TNFAMT (11-digit implied-cents amount, sign carried separately in TNFAMN)
        // as the 6-digit field. TNFAUT is a fixed 6 digits, so an amount of $10,000.00 or more cannot be
        // represented; it is clamped (an over-long value fails validation and the subscriber ACKs and
        // DROPS the message) and logged at Error level because the emitted value is deliberately wrong.
        private string? AuthNumberFromAmount(string? amount)
        {
            string digits = (amount ?? "").Trim();
            if (digits.Length == 0 || !digits.All(char.IsDigit))
                return PadOrTruncate("", 6);

            digits = digits.TrimStart('0');
            if (digits.Length > 6)
            {
                SimpleLogger.LogError(
                    $"✗ TNFAUT overflow: void gift card tender amount {amount} exceeds the 6-digit field; clamping to 9999.99");
                return "999999";
            }
            return digits.PadLeft(6, '0');
        }

        // SODA item detection: item.altIds[] contains type="sodaType" with value="SODA".
        private bool IsItemSoda(TransactionItem item)
        {
            return item.Item?.AltIds?.Any(a =>
                string.Equals(a.Type, "sodaType", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(a.Value, "SODA", StringComparison.OrdinalIgnoreCase)) ?? false;
        }

        // Endless Aisle detection: item.altIds[] contains type="sodaType" with value="ENDLESS_AISLE".
        // Deliberately keyed off sodaType rather than lineBusiness.detailType, which the payload also
        // carries: sodaType keeps detection identical in shape to every other flow, whereas
        // detailType was introduced for Endless Aisle alone (confirmed with Rona 08/12/26). An EA
        // line therefore prints SLFLNT=42 regardless of what detailType says.
        private bool IsItemEndlessAisle(TransactionItem item)
        {
            return item.Item?.AltIds?.Any(a =>
                string.Equals(a.Type, "sodaType", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(a.Value, "ENDLESS_AISLE", StringComparison.OrdinalIgnoreCase)) ?? false;
        }

        // Web Tendering detection: item.altIds[] contains type="sodaType" with value="WEB_TENDERING"
        // (MIM-10971). Same shape as the SODA and Endless Aisle checks above; sodaType carries one
        // value per item, so the three are mutually exclusive.
        private bool IsItemWebTendering(TransactionItem item)
        {
            return item.Item?.AltIds?.Any(a =>
                string.Equals(a.Type, "sodaType", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(a.Value, "WEB_TENDERING", StringComparison.OrdinalIgnoreCase)) ?? false;
        }

        // The SODA reference on a Web Tendering transaction. Unlike SODA, which carries it in
        // item.altIds as sodaRef, Web Tendering puts it on the first tender's EMV tags.
        private string GetWebTenderingInvoiceNumber(RetailEvent retailEvent)
        {
            return retailEvent.Transaction?.Tenders?.FirstOrDefault()?.Card?.Emv?.Tags?.InvoiceNumber ?? "";
        }

        // The web order total on an Endless Aisle line, always positive. extendedPrice is the
        // authoritative "web order total"; unitPrice is the fallback. originalUnitPrice is NOT
        // usable — the sale capture carries 0.00 there while the real value sits in the other two.
        private decimal GetEndlessAisleTotal(TransactionItem item)
        {
            if (decimal.TryParse(item.Pricing?.ExtendedPrice?.Value, out decimal ext) && ext != 0)
                return Math.Abs(ext);
            if (decimal.TryParse(item.Pricing?.UnitPrice?.Value, out decimal unit) && unit != 0)
                return Math.Abs(unit);
            return 0;
        }

        // SODA reference id from item.altIds[] entry with type="sodaRef".
        private string? GetItemSodaRefId(TransactionItem item)
        {
            return item.Item?.AltIds?.FirstOrDefault(a =>
                string.Equals(a.Type, "sodaRef", StringComparison.OrdinalIgnoreCase))?.Value;
        }

        // SODA subtype: Deposit when last 2 chars of sodaRef == "00"; Tender otherwise.
        private bool IsItemSodaDeposit(TransactionItem item)
        {
            string? refId = GetItemSodaRefId(item);
            return !string.IsNullOrEmpty(refId) && refId.Length >= 2 &&
                   refId.Substring(refId.Length - 2) == "00";
        }

        // Check if transaction has a gift card TENDER (customer paying with a gift card).
        // Item-level gift card activations are handled per-item via IsGiftCardActivation().
        private bool HasGiftCardTender(RetailEvent retailEvent)
        {
            if (retailEvent.Transaction?.Tenders != null)
            {
                foreach (var tender in retailEvent.Transaction.Tenders)
                {
                    if (tender.Method == "GIFT_CARD")
                    {
                        return true;
                    }
                }
            }
            return false;
        }

        // Explicit ADJUSTMENT leg pairing. A price adjustment carries each SKU twice: a return leg
        // at the original price and a re-sale leg at the adjusted price. The payload links them —
        // the sale leg's parentLineId is the return leg's lineId — so pair on that rather than on
        // SKU (collides when one SKU is adjusted twice) or on pricing signs (a $0 leg has none).
        //
        // parentLineId is overloaded: on an EPP coverage item it points at the covered SKU's line.
        // A link therefore only counts as an adjustment pair when both ends carry the same SKU,
        // which an EPP plan and the item it covers never do.
        private sealed class AdjustmentPairing
        {
            private static readonly AdjustmentPairing Empty = new();
            private readonly Dictionary<string, TransactionItem> _pairOf = new();
            private readonly HashSet<string> _saleLegs = new();

            public static AdjustmentPairing Build(RetailEvent retailEvent)
            {
                var items = retailEvent.Transaction?.Items;
                if (retailEvent.Transaction?.TransactionType != "ADJUSTMENT" || items == null)
                    return Empty;

                var byLineId = new Dictionary<string, TransactionItem>();
                foreach (var item in items)
                    if (!string.IsNullOrEmpty(item.LineId))
                        byLineId[item.LineId] = item;

                var pairing = new AdjustmentPairing();
                foreach (var saleLeg in items)
                {
                    if (string.IsNullOrEmpty(saleLeg.LineId) || string.IsNullOrEmpty(saleLeg.ParentLineId))
                        continue;
                    if (!byLineId.TryGetValue(saleLeg.ParentLineId, out TransactionItem? returnLeg))
                        continue;
                    if (string.IsNullOrEmpty(saleLeg.Item?.Sku) || saleLeg.Item.Sku != returnLeg.Item?.Sku)
                        continue;

                    pairing._saleLegs.Add(saleLeg.LineId);
                    pairing._pairOf[saleLeg.LineId] = returnLeg;
                    if (!string.IsNullOrEmpty(returnLeg.LineId))
                        pairing._pairOf[returnLeg.LineId] = saleLeg;
                }
                return pairing;
            }

            /// The re-sale half of a pair (the one carrying parentLineId).
            public bool IsSaleLeg(TransactionItem item) =>
                item.LineId != null && _saleLegs.Contains(item.LineId);

            /// Either half of a pair — false for an item that was never paired.
            public bool IsPaired(TransactionItem item) =>
                item.LineId != null && _pairOf.ContainsKey(item.LineId);

            /// The opposite half, or null when unpaired.
            public TransactionItem? PairOf(TransactionItem item) =>
                item.LineId != null && _pairOf.TryGetValue(item.LineId, out TransactionItem? pair) ? pair : null;
        }

        // A line prints with return semantics when the whole transaction is a RETURN, or — on a
        // price ADJUSTMENT — when this item is the return half of a pair. Pairing is explicit
        // (see AdjustmentPairing); the pricing-sign test is only a fallback for an adjustment item
        // that carries no usable parentLineId link.
        private bool IsReturnLine(RetailEvent retailEvent, TransactionItem item, AdjustmentPairing pairing)
        {
            string transType = retailEvent.Transaction?.TransactionType ?? "";
            if (IsReturnTransactionType(transType)) return true;
            if (transType != "ADJUSTMENT") return false;

            if (pairing.IsPaired(item)) return !pairing.IsSaleLeg(item);

            if (decimal.TryParse(item.Pricing?.ExtendedPrice?.Value, out decimal ext) && ext != 0)
                return ext < 0;
            if (decimal.TryParse(item.Pricing?.OriginalUnitPrice?.Value, out decimal orig) && orig != 0)
                return orig < 0;
            return (item.Quantity?.Value ?? 0) < 0;
        }

        // ── Gift Card Activation detection ──

        // Check if a transaction item is a GC activation (has giftCard object)
        private bool IsGiftCardActivation(TransactionItem item)
        {
            if (item.GiftCard != null) return true;

            // Some ORAE payloads signal a GC activation only via the item attribute,
            // with no giftCard node (e.g. promo gift cards). Treat any non-empty,
            // non-"0" x-giftcard-activation flag as an activation.
            return item.Attributes != null &&
                item.Attributes.TryGetValue("x-giftcard-activation", out string? flag) &&
                !string.IsNullOrWhiteSpace(flag) &&
                flag != "0";
        }

        // Check if a GC activation is Promotional (discounts[].discountId == "PromoGiftCard")
        private bool IsPromoGiftCard(TransactionItem item)
        {
            if (item.Discounts == null) return false;
            return item.Discounts.Any(d => d.DiscountId == "PromoGiftCard");
        }

        // Check if transaction contains any GC activation items
        private bool HasGiftCardActivation(RetailEvent retailEvent)
        {
            return retailEvent.Transaction?.Items?.Any(IsGiftCardActivation) ?? false;
        }

        // Check if transaction contains any Promo GC activations
        private bool HasPromoGiftCardActivation(RetailEvent retailEvent)
        {
            return retailEvent.Transaction?.Items?.Any(i => IsGiftCardActivation(i) && IsPromoGiftCard(i)) ?? false;
        }

        // Sum of an item's PromoGiftCard discount applied amounts — the promotional value booked for that GC.
        private decimal GetItemPromoDiscountAmount(TransactionItem item)
        {
            decimal total = 0;
            if (item.Discounts == null) return total;
            foreach (var discount in item.Discounts)
            {
                if (discount.DiscountId == "PromoGiftCard" && discount.AppliedAmount?.Value != null &&
                    decimal.TryParse(discount.AppliedAmount.Value, out decimal promoAmount))
                {
                    total += promoAmount;
                }
            }
            return total;
        }

        // Calculate total promo GC value (for PP tender line).
        // PP = "promotional value being booked" per Gift_Card_Activation_Rules.docx, which is the
        // PromoGiftCard discount applied amount (the value funded by the promo) — NOT the gift card's
        // resulting balance (giftCard.amount.value).
        private decimal GetPromoGiftCardTotal(RetailEvent retailEvent)
        {
            decimal total = 0;
            if (retailEvent.Transaction?.Items == null) return total;
            foreach (var item in retailEvent.Transaction.Items)
            {
                if (!IsGiftCardActivation(item) || !IsPromoGiftCard(item)) continue;
                total += GetItemPromoDiscountAmount(item);
            }
            return total;
        }

        // Gift card token (giftCard.cardToken) for the first GC activation — used as TNFCCD on the PC line
        // Every GC activation item in the transaction, in item order. Each one gets its own PC
        // tender line, so a cart with two activations emits two PC lines carrying their own tokens.
        private IEnumerable<TransactionItem> GetGiftCardActivations(RetailEvent retailEvent) =>
            retailEvent.Transaction?.Items?.Where(IsGiftCardActivation) ?? [];

        // Card token of a GC activation item. Promo GCs may carry no giftCard node at all
        // (attribute-only activations), in which case the PC line's card number stays blank.
        private string GetGiftCardToken(TransactionItem item) =>
            item.GiftCard?.CardToken ?? "";

        // Original unit price (the value loaded onto the card) of a GC activation item — used for
        // the PC tender AuthNumber (TNFAUT) and ReferenceDesc (TNFRDS). Promo GCs carry the loaded
        // value in OriginalUnitPrice while UnitPrice is $0, so OriginalUnitPrice is authoritative.
        private decimal GetGiftCardOriginalUnitPrice(TransactionItem item)
        {
            if (item.Pricing?.OriginalUnitPrice?.Value != null &&
                decimal.TryParse(item.Pricing.OriginalUnitPrice.Value, out decimal price))
            {
                return price;
            }
            return 0;
        }

        // Get customer ID from transaction
        // Currently returns empty as Transaction doesn't have Customer property
        // Ready for future enhancement when customer data is available
        private string GetCustomerId(RetailEvent retailEvent)
        {
            return retailEvent.Actor?.Customer?.CustomerIdToken ?? "";
        }

        // Determine if store is in western region (BC, AB, SK, MB) based on store ID
        private bool IsWesternRegionStore(string storeId)
        {
            if (!int.TryParse(storeId, out int storeNum))
            {
                return false;
            }

            // Western region stores (BC, AB, SK, MB) based on CSV data:
            // BC/AB/SK/MB stores: 170, 286, 384, 489, 103-104, 611-647, 61XXX, 62450, 63XXX, 64670, 65950
            // Plus specific 82XXX and 83XXX stores in western provinces

            // Single store IDs
            if (storeNum == 170 || storeNum == 286 || storeNum == 384 || storeNum == 489 ||
                storeNum == 103 || storeNum == 104)
            {
                return true;
            }

            // 6XX range (AB stores)
            if (storeNum >= 611 && storeNum <= 647)
            {
                return true;
            }

            // 61XXX range (BC stores)
            if (storeNum >= 61000 && storeNum <= 61999)
            {
                return true;
            }

            // 62450 (AB), 63XXX (SK), 64670 (MB), 65950 (BC)
            if (storeNum == 62450 || (storeNum >= 63000 && storeNum <= 63999) ||
                storeNum == 64670 || storeNum == 65950)
            {
                return true;
            }

            // Western 82XXX and 83XXX stores
            if (storeNum == 82952 || storeNum == 82953 || storeNum == 88007 ||
                storeNum == 83059 || storeNum == 83105 || storeNum == 83158 || storeNum == 83211 ||
                storeNum == 83230 || storeNum == 83309 || storeNum == 83313 || storeNum == 83318 ||
                storeNum == 83706 || storeNum == 83714 || storeNum == 83323 || storeNum == 83330 ||
                storeNum == 83702 || storeNum == 83704 || storeNum == 83285 || storeNum == 83718 ||
                storeNum == 83163 || storeNum == 83208)
            {
                return true;
            }

            // All other stores are eastern region (ON, QC)
            return false;
        }

       // Maps a transactionBurned event to a RecordSet with a single TenderRecord (TNFTTP = "99")
        private RecordSet MapTransactionBurned(RetailEvent retailEvent)
        {
            // Parse storeId as integer for PolledStore fields
            int? polledStoreInt = null;
            if (int.TryParse(retailEvent.BusinessContext?.Store?.StoreId, out int storeId))
            {
                polledStoreInt = storeId;
            }

            // Apply timezone adjustment
            DateTime transactionDateTime = ApplyTimezoneAdjustment(
                retailEvent.OccurredAt.UtcDateTime,
                retailEvent.BusinessContext?.Store?.TimeZone,
                retailEvent.BusinessContext?.Store?.StoreId);

            int pollCen = 1;
            int pollDate = GetDateAsInt(transactionDateTime);
            int createCen = 1;
            int createDate = pollDate;
            int createTime = GetTimeAsInt(transactionDateTime);

            var tenderRecord = CreateBaseTenderRecord(
                transactionDateTime, "99", retailEvent,
                polledStoreInt, pollCen, pollDate, createCen, createDate, createTime);

            tenderRecord.FundCode = "CA";
            tenderRecord.Amount = "00000000000";
            tenderRecord.AmountNegativeSign = " ";
            tenderRecord.TransactionSeq = "00001";
            tenderRecord.CustomerMember = "00000000";

            // Log audit info
            string auditCode = retailEvent.Audit?.Code ?? "";
            string auditMessage = retailEvent.Audit?.Message ?? "";
            SimpleLogger.LogInfo($"transactionBurned: audit.code={auditCode}, audit.message={auditMessage}");

            return new RecordSet
            {
                OrderRecords = new List<OrderRecord>(),
                TenderRecords = new List<TenderRecord> { tenderRecord }
            };
        }

        // Get date as integer in YYMMDD format
        private int GetDateAsInt(DateTime date)
        {
            return int.Parse(date.ToString("yyMMdd"));
        }

        // Get time as integer in HHMMSS format
        private int GetTimeAsInt(DateTime date)
        {
            return int.Parse(date.ToString("HHmmss"));
        }

        // Create a TenderRecord with all common fields populated.
        // Caller sets FundCode, Amount, AmountNegativeSign, and card fields (if applicable).
        private TenderRecord CreateBaseTenderRecord(
            DateTime transactionDateTime,
            string mappedTransactionTypeSLFTTP,
            RetailEvent retailEvent,
            int? polledStoreInt, int pollCen, int pollDate,
            int createCen, int createDate, int createTime)
        {
            var rec = new TenderRecord
            {
                TransactionDate = transactionDateTime.ToString("yyMMdd"),
                TransactionTime = transactionDateTime.ToString("HHmmss"),
                TransactionType = mappedTransactionTypeSLFTTP,
                TransactionNumber = PadNumeric(retailEvent.BusinessContext?.Workstation?.SequenceNumber?.ToString(), 5),
                TransactionSeq = "00000", // Placeholder - updated after grouping
                RegisterID = PadNumeric(retailEvent.BusinessContext?.Workstation?.RegisterId, 3),
                PolledStore = polledStoreInt,
                PollCen = pollCen,
                PollDate = pollDate,
                CreateCen = createCen,
                CreateDate = createDate,
                CreateTime = createTime,
                Status = " "
            };

            // Reference fields - always blank
            rec.ReferenceCode = "";
            rec.ReferenceDesc = "";

            // Card fields - default empty (overridden by caller for card tenders)
            rec.CreditCardNumber = PadOrTruncate("", 19);
            rec.AuthNumber = PadOrTruncate("", 6);
            rec.MagStripeFlag = " ";
            rec.CardExpirationDate = "0000";
            rec.PaymentHashValue = "";

            // Customer/Clerk fields
            rec.CustomerMember = "";
            rec.PostalCode = "";
            rec.Clerk = PadNumeric(retailEvent.BusinessContext?.Workstation?.RegisterId, 5);

            // Employee sale ID
            rec.EmployeeSaleId = (mappedTransactionTypeSLFTTP == "04") ? "#####" : "";

            // Email
            rec.EReceiptEmail = "";

            // Blank fields
            rec.SalesStore = 0;
            rec.InvStore = 0;
            rec.OriginalTransNumber = "";
            rec.CustomerType = " ";
            rec.OrderNumber = "";
            rec.ProjectNumber = "";

            return rec;
        }

        // Parse item-level taxes and map to OrderRecord tax fields
        private string ParseItemTaxes(TransactionItem item, OrderRecord orderRecord, RetailEvent retailEvent)
        {
            // Detect province/state for tax logic
            string? province = GetProvince(retailEvent);
            bool isOntario = province?.ToUpper() == "ON" || province?.ToUpper() == "ONTARIO";
            bool isGstOnlyProvince = province?.ToUpper() is "AB";

            // Tax flags - default to N
            orderRecord.ChargedTax1 = "N";
            orderRecord.ChargedTax2 = "N";
            orderRecord.ChargedTax3 = "N";
            orderRecord.ChargedTax4 = "N";

            // Check if item has item-level taxes
            if (item.Taxes != null && item.Taxes.Count > 0)
            {
                // Process each tax detail
                foreach (var tax in item.Taxes)
                {
                    // Skip if tax is exempt
                    if (tax.TaxExempt == true)
                    {
                        continue;
                    }

                    // Check if tax amount is greater than zero
                    decimal taxAmount = 0;
                    if (tax.TaxAmount?.Value != null)
                    {
                        decimal.TryParse(tax.TaxAmount.Value, out taxAmount);
                    }

                    // Zero means the tax wasn't charged. Returns carry negative tax amounts for
                    // taxes that WERE charged on the original sale, so only skip on zero —
                    // otherwise every SLFTX1-4 flag stays "N" on return lines.
                    if (taxAmount == 0)
                        continue;

                    // A tax that names its own jurisdiction is classified by it. Keying off the
                    // STORE's province instead sent a QC purchase returned at an ON store through
                    // the Ontario rate split, setting SLFTX4 instead of SLFTX1/SLFTX2.
                    //   TX1 = provincial sales tax (PST/QST)   TX3 = Ontario full HST (13%)
                    //   TX2 = federal GST                      TX4 = Ontario partial HST (5%)
                    // A tax with no recognised region keeps the historical store-province
                    // heuristics below, which default an ambiguous Ontario tax to full HST.
                    string flagRegion = tax.Jurisdiction?.Region?.Trim().ToUpper() ?? "";
                    if (flagRegion is "HON" or "HON1" or "FED" or "PQ" or "BC" or "MB" or "SK"
                                   or "HNB" or "HNF" or "HNS" or "HPE")
                    {
                        switch (flagRegion)
                        {
                            case "HON":  orderRecord.ChargedTax3 = "Y"; break;
                            case "HON1": orderRecord.ChargedTax4 = "Y"; break;
                            case "FED":  orderRecord.ChargedTax2 = "Y"; break;
                            case "HNB":
                            case "HNF":
                            case "HNS":
                            case "HPE":
                                // Atlantic HST is harmonized provincial + federal
                                orderRecord.ChargedTax1 = "Y";
                                orderRecord.ChargedTax2 = "Y";
                                break;
                            default:
                                // PQ, BC, MB, SK — provincial sales tax
                                orderRecord.ChargedTax1 = "Y";
                                break;
                        }
                    }
                    else
                    {
                        // Map tax type/category to ChargedTax1-4 flags
                        string? taxType = tax.TaxType?.ToUpper() ?? tax.TaxCategory?.ToUpper() ?? tax.TaxCode?.ToUpper();
    
                        // Alberta: GST-only province, all taxes are federal GST -> SLFTX2 = Y
                        if (isGstOnlyProvince)
                        {
                            orderRecord.ChargedTax2 = "Y";
                        }
                        // Fallback: if taxType is not set, determine from rate
                        if (string.IsNullOrEmpty(taxType))
                        {
                            if (!string.IsNullOrEmpty(tax.RatePercent) && decimal.TryParse(tax.RatePercent, out decimal fallbackRate))
                            {
                                taxType = (fallbackRate >= 4 && fallbackRate <= 6) ? "GST" : "PST";
                            }
                            else if (tax.TaxRate != null)
                            {
                                taxType = (tax.TaxRate.Value >= 0.04m && tax.TaxRate.Value <= 0.06m) ? "GST" : "PST";
                            }
                            else
                            {
                                taxType = "GST"; // Default unknown to federal GST
                            }
                        }
    
                        // Ontario-specific logic:
                        // SLFTX3 = Y for HST (13%)
                        // SLFTX4 = Y for Partial HST / GST (5%)
                        else if (isOntario)
                        {
                            // Determine if this is full HST (13%) or Partial HST (5%) based on rate
                            bool isFullHst = true; // Default to full HST
    
                            // Check by ratePercent
                            if (!string.IsNullOrEmpty(tax.RatePercent) && decimal.TryParse(tax.RatePercent, out decimal ratePercent))
                            {
                                isFullHst = ratePercent >= 10; // 13% is HST, 5% is Partial HST
                            }
                            // Check by taxRate (decimal form)
                            else if (tax.TaxRate != null)
                            {
                                isFullHst = tax.TaxRate.Value >= 0.10m; // 0.13 is HST, 0.05 is Partial HST
                            }
                            // Check by jurisdiction region
                            else if (!string.IsNullOrEmpty(tax.Jurisdiction?.Region))
                            {
                                string region = tax.Jurisdiction.Region.ToUpper();
                                isFullHst = region == "HON" || region.Contains("HST");
                                // HON1 indicates Partial HST
                                if (region == "HON1") isFullHst = false;
                            }
    
                            if (isFullHst)
                            {
                                // Full HST (13%) -> SLFTX3 = Y
                                orderRecord.ChargedTax3 = "Y";
                                orderRecord.ChargedTax4 = "N";
                            }
                            else
                            {
                                // Partial HST / GST (5%) -> SLFTX4 = Y
                                orderRecord.ChargedTax3 = "N";
                                orderRecord.ChargedTax4 = "Y";
                            }
                        }
                        else
                        {
                            // Non-Ontario provinces: use original logic
                            switch (taxType)
                            {
                                case "PST":
                                case "PROVINCIAL":
                                case "STATE":
                                    orderRecord.ChargedTax1 = "Y";
                                    break;
                                case "GST":
                                case "FEDERAL":
                                case "VAT":
                                case "NATIONAL":
                                    orderRecord.ChargedTax2 = "Y";
                                    break;
                                case "HST":
                                case "HARMONIZED":
                                    // HST is combined PST+GST for non-Ontario
                                    orderRecord.ChargedTax1 = "Y";
                                    orderRecord.ChargedTax2 = "Y";
                                    break;
                                case "QST":
                                case "QUEBEC":
                                    orderRecord.ChargedTax1 = "Y";
                                    orderRecord.ChargedTax3 = "Y";
                                    break;
                                case "MUNICIPAL":
                                case "LOCAL":
                                case "CITY":
                                    orderRecord.ChargedTax4 = "Y";
                                    break;
                                default:
                                    // Unrecognized tax types - do not set any flag
                                    break;
                            }
                        }
                    }

                    // Set tax authority code from first tax with authority
                    if (string.IsNullOrEmpty(orderRecord.TaxAuthCode) && !string.IsNullOrEmpty(tax.TaxAuthority))
                    {
                        orderRecord.TaxAuthCode = PadOrTruncate(tax.TaxAuthority, 6);
                    }

                    // Set tax rate code from first tax with code
                    if (string.IsNullOrEmpty(orderRecord.TaxRateCode) && !string.IsNullOrEmpty(tax.TaxCode))
                    {
                        orderRecord.TaxRateCode = PadOrTruncate(tax.TaxCode, 6);
                    }
                }

                // If no tax authority/rate codes found in item taxes, use store tax area
                if (string.IsNullOrEmpty(orderRecord.TaxAuthCode) &&
                    !string.IsNullOrEmpty(retailEvent.BusinessContext?.Store?.TaxArea))
                {
                    orderRecord.TaxAuthCode = PadOrTruncate(retailEvent.BusinessContext.Store.TaxArea, 6);
                }

                if (string.IsNullOrEmpty(orderRecord.TaxRateCode) &&
                    !string.IsNullOrEmpty(retailEvent.BusinessContext?.Store?.TaxArea))
                {
                    orderRecord.TaxRateCode = PadOrTruncate(retailEvent.BusinessContext.Store.TaxArea, 6);
                }
            }
            else
            {
                // No item-level taxes: item is tax-exempt, all SLFTX flags stay "N"
                // Do NOT fall back to transaction-level tax totals, as that would
                // incorrectly mark tax-exempt items (donations, deposits, water bottles, etc.)
                // as taxed.
            }

            // SLFTCD on tax records: use taxCode from the first tax that has a jurisdiction
            string taxRateCodeForTaxRecords = "";
            if (item.Taxes != null)
            {
                foreach (var tax in item.Taxes)
                {
                    if (tax.Jurisdiction != null && !string.IsNullOrEmpty(tax.TaxCode))
                    {
                        taxRateCodeForTaxRecords = PadOrTruncate(tax.TaxCode, 6) ?? "";
                        break;
                    }
                }
            }

            // SLFTCD - TaxRateCode should always be blank for order records
            orderRecord.TaxRateCode = "";

            // SLFACD - TaxAuthCode should always be blank for order records
            orderRecord.TaxAuthCode = "";

            // A tax entry flagged status="A" was manually exempted at the register. It arrives
            // zeroed, so the loop above leaves its flag at "N" and MMS cannot tell an exempted tax
            // from one that never applied. The flag is therefore overwritten with a letter.
            //
            // QC, AB and BC mark the flag belonging to the waived tax (MIM-10984), leaving
            // SLFTX3/SLFTX4 at "N":
            //   "D" - a First Nation exemption (FIRST_NATION, FIRST_NATION_PARTIAL). "O" is
            //         Ontario-only, so First Nation outside Ontario prints "D" (MIM-11551)
            //   "E" - any other programme (e.g. PST_ONLY, PROVINCIAL_GOVERNMENT)
            // MB and SK are not in that ticket and have no capture; they are included because they
            // are structurally identical to BC. Ontario (MIM-10106) is in production and records
            // the exemption in SLFTX3 whichever tax was waived, so it is left exactly as it was —
            // as is any province with no rule of its own, which keeps SLFTX3 rather than losing
            // the exemption to a bucket the marker switch does not cover.
            bool isTaxExemptTransaction = retailEvent.Transaction?.Qualifiers?.IsTaxExemptTransaction == true;
            if (isTaxExemptTransaction && item.Taxes != null)
            {
                List<TaxDetail> exemptedTaxes = item.Taxes
                    .Where(t => string.Equals(t.Status, "A", StringComparison.OrdinalIgnoreCase))
                    .ToList();

                bool marksWaivedTax = province?.ToUpperInvariant() is "QC" or "BC" or "AB" or "MB" or "SK";
                if (!marksWaivedTax)
                {
                    if (exemptedTaxes.Count > 0)
                        orderRecord.ChargedTax3 = "O";
                }
                else
                {
                    string program = retailEvent.Transaction?.TaxExemption?.Program?.Trim().ToUpperInvariant() ?? "";
                    string marker = program is "FIRST_NATION" or "FIRST_NATION_PARTIAL" ? "D" : "E";

                    foreach (TaxDetail exemptedTax in exemptedTaxes)
                    {
                        // Only the two buckets the specification covers are marked. An unrecognised
                        // bucket keeps "N" rather than guessing which flag the exemption belongs to.
                        switch (ClassifyTaxBucket(exemptedTax, province, isOntario, isGstOnlyProvince))
                        {
                            case "FED":
                                orderRecord.ChargedTax2 = marker;
                                break;
                            case "PQ":
                            case "BC":
                            case "MB":
                            case "SK":
                                orderRecord.ChargedTax1 = marker;
                                break;
                        }
                    }
                }
            }

            return taxRateCodeForTaxRecords;
        }

        // Read a value from the root-level extensions bag; returns "" when absent.
        private string GetExtension(RetailEvent retailEvent, string key)
        {
            if (retailEvent.Extensions != null && retailEvent.Extensions.TryGetValue(key, out var value))
            {
                return value ?? "";
            }
            return "";
        }

        // Helper method to format currency values to fixed-length strings
        private string FormatCurrency(string? value, int length = 9)
        {
            if (string.IsNullOrEmpty(value))
                return ""; // Return empty string for blank currency fields

            // Parse and convert to cents (remove decimal point)
            if (decimal.TryParse(value, out decimal amount))
            {
                long cents = (long)Math.Round(amount * 100, MidpointRounding.AwayFromZero);
                return cents.ToString().PadLeft(length, '0');
            }

            SimpleLogger.LogWarning($"⚠ FormatCurrency: unable to parse '{value}' as decimal, returning empty");
            return ""; // Default to empty string if parse fails
        }

        // Helper method to format currency with separate sign field
        private (string amount, string sign) FormatCurrencyWithSign(string? value, int length = 9)
        {
            if (string.IsNullOrEmpty(value))
            {
                return ("", ""); // Return empty string for amount and sign
            }

            if (decimal.TryParse(value, out decimal amount))
            {
                bool isNegative = amount < 0;
                long cents = (long)Math.Round(Math.Abs(amount) * 100, MidpointRounding.AwayFromZero);
                string formattedAmount = cents.ToString().PadLeft(length, '0');
                string sign = isNegative ? "-" : ""; // Use empty string for positive/no sign
                return (formattedAmount, sign);
            }

            SimpleLogger.LogWarning($"⚠ FormatCurrencyWithSign: unable to parse '{value}' as decimal, returning empty");
            return ("", ""); // Default to empty strings
        }

        // Check if a currency value string is zero, empty, or null
        private bool IsZeroOrEmpty(string? value)
        {
            if (string.IsNullOrEmpty(value))
                return true;

            if (decimal.TryParse(value, out decimal amount))
                return amount == 0m;

            SimpleLogger.LogWarning($"⚠ IsZeroOrEmpty: unable to parse '{value}' as decimal, treating as zero");
            return true;
        }

        // Helper method to pad or truncate string to exact required length
        private string? PadOrTruncate(string? value, int length)
        {
            if (string.IsNullOrEmpty(value))
            {
                return ""; // Return empty string for blank fields
            }

            if (value.Length > length)
            {
                return value.Substring(0, length); // Truncate if too long
            }

            if (value.Length < length)
            {
                return value.PadRight(length, ' '); // Pad with spaces if too short
            }

            return value; // Exact length
        }

        // Helper method to pad numeric fields with leading zeros
        private string? PadNumeric(string? value, int length)
        {
            if (string.IsNullOrEmpty(value))
            {
                return ""; // Return empty string for blank numeric fields
            }

            if (value.Length > length)
            {
                return value.Substring(0, length); // Truncate if too long
            }

            if (value.Length < length)
            {
                return value.PadLeft(length, '0'); // Pad with leading zeros if too short
            }

            return value; // Exact length
        }

        // Log a warning and return a default value (used in switch expressions)
        private static string LogAndDefault(string message, string defaultValue)
        {
            SimpleLogger.LogWarning(message);
            return defaultValue;
        }

        // Get province/state from retail event (for tax logic)
        private string? GetProvince(RetailEvent retailEvent)
        {
            // Try to extract province from tax area code
            // Common patterns: "ON" for Ontario, "QC" for Quebec, etc.
            string? taxArea = retailEvent.BusinessContext?.Store?.TaxArea;

            if (!string.IsNullOrEmpty(taxArea))
            {
                // If tax area starts with province code, extract it
                if (taxArea.Length >= 2)
                {
                    string prefix = taxArea.Substring(0, 2).ToUpper();

                    // Canadian provinces
                    if (prefix == "ON" || prefix == "QC" || prefix == "BC" ||
                        prefix == "AB" || prefix == "MB" || prefix == "SK" ||
                        prefix == "NS" || prefix == "NB" || prefix == "PE" ||
                        prefix == "NL" || prefix == "YT" || prefix == "NT" || prefix == "NU")
                    {
                        return prefix;
                    }
                }

                // Check if tax area contains province name
                string taxAreaUpper = taxArea.ToUpper();
                if (taxAreaUpper.Contains("ONTARIO") || taxAreaUpper.Contains("HON"))
                    return "ON";
                if (taxAreaUpper.Contains("QUEBEC"))
                    return "QC";
                if (taxAreaUpper.Contains("BRITISH") || taxAreaUpper.Contains("BC"))
                    return "BC";
            }

            // TODO: Add province field to Store class for explicit province detection
            // For now, return null if unable to detect
            return null;
        }

        // Get the EPP coverage identifier value from an EPP item
        private string? GetEPPCoverageIdentifier(TransactionItem item)
        {
            if (item.Attributes != null &&
                item.Attributes.TryGetValue("x-epp-coverage-identifier", out string? value))
            {
                return value;
            }
            return null;
        }

        // Determine tax authority code based on tax rate and jurisdiction
        private string DetermineTaxAuthority(RetailEvent retailEvent, decimal totalTax)
        {
            // Check item-level taxes for rate information
            if (retailEvent.Transaction?.Items != null)
            {
                foreach (var item in retailEvent.Transaction.Items)
                {
                    if (item.Taxes != null)
                    {
                        foreach (var tax in item.Taxes)
                        {
                            if (tax.TaxRate != null)
                            {
                                decimal rate = tax.TaxRate.Value;

                                // HST is 13% in Ontario
                                if (Math.Abs(rate - 0.13m) < 0.001m)
                                    return "HON"; // 13% HST

                                // GST is 5% federal
                                if (Math.Abs(rate - 0.05m) < 0.001m)
                                    return "HON1"; // 5% GST
                            }

                            // Check tax authority from tax detail
                            if (!string.IsNullOrEmpty(tax.TaxAuthority))
                                return PadOrTruncate(tax.TaxAuthority, 6) ?? "HON";
                        }
                    }
                }
            }

            // Calculate effective tax rate from totals
            // Calculate subtotal as: Net - Tax (pre-tax amount)
            if (retailEvent.Transaction?.Totals?.Net?.Value != null &&
                decimal.TryParse(retailEvent.Transaction.Totals.Net.Value, out decimal netAmount))
            {
                decimal subtotal = netAmount - totalTax;

                if (subtotal > 0)
                {
                    decimal effectiveRate = totalTax / subtotal;

                    // Check if rate is close to 13% (HST)
                    if (Math.Abs(effectiveRate - 0.13m) < 0.01m)
                        return "HON"; // ~13% = HST
                    // Check if rate is close to 5% (GST)
                    else if (Math.Abs(effectiveRate - 0.05m) < 0.01m)
                        return "HON1"; // ~5% = GST
                }
            }
            // Alternative: Calculate subtotal as Gross - Discounts
            else if (retailEvent.Transaction?.Totals?.Gross?.Value != null &&
                     decimal.TryParse(retailEvent.Transaction.Totals.Gross.Value, out decimal grossAmount))
            {
                decimal discountAmount = 0;
                if (retailEvent.Transaction?.Totals?.Discounts?.Value != null)
                {
                    decimal.TryParse(retailEvent.Transaction.Totals.Discounts.Value, out discountAmount);
                }

                decimal subtotal = grossAmount - discountAmount;

                if (subtotal > 0)
                {
                    decimal effectiveRate = totalTax / subtotal;

                    // Check if rate is close to 13% (HST)
                    if (Math.Abs(effectiveRate - 0.13m) < 0.01m)
                        return "HON"; // ~13% = HST
                    // Check if rate is close to 5% (GST)
                    else if (Math.Abs(effectiveRate - 0.05m) < 0.01m)
                        return "HON1"; // ~5% = GST
                }
            }

            // Check province to determine default
            string? province = GetProvince(retailEvent);
            if (province?.ToUpper() == "ON" || province?.ToUpper() == "ONTARIO")
                return "HON"; // Ontario defaults to HST

            // Default to HON for unknown cases
            return "HON";
        }

        // Map Tax Authority Code to Sales Transaction Line Type (SLFLNT) for tax records
        // Based on TBLFLD TAXTXC mapping table
        // Buckets an item tax by its own jurisdiction region so cross-region transactions print
        // each tax under its own authority. Region-less taxes fall back to the store province's
        // historical heuristics (rate split in ON, type/rate split in GST+PST provinces, single
        // GST line in AB), preserving pre-existing same-region behaviour.
        private string ClassifyTaxBucket(TaxDetail tax, string? province, bool isOntario, bool isGstOnlyProvince)
        {
            string region = tax.Jurisdiction?.Region?.Trim().ToUpper() ?? "";
            if (region is "HON" or "HON1" or "FED" or "PQ" or "BC" or "MB" or "SK" or "HNB" or "HNF" or "HNS" or "HPE")
                return region;

            if (isGstOnlyProvince)
                return "FED"; // AB: everything consolidates into the single GST line

            if (isOntario)
            {
                if (!string.IsNullOrEmpty(tax.RatePercent) && decimal.TryParse(tax.RatePercent, out decimal ratePercent))
                    return ratePercent >= 10 ? "HON" : "HON1"; // 13% full HST vs 5% partial/GST
                if (tax.TaxRate != null)
                    return tax.TaxRate.Value >= 0.10m ? "HON" : "HON1";
                if (region.Contains("HST"))
                    return "HON";
                return "HON1";
            }

            // GST+PST provinces (BC, MB, SK, QC)
            string provincialAuth = province?.ToUpper() == "QC" ? "PQ" : (province?.ToUpper() ?? "");
            string? taxType = tax.TaxType?.ToUpper() ?? tax.TaxCategory?.ToUpper() ?? tax.TaxCode?.ToUpper();
            if (taxType is "GST" or "FEDERAL" or "VAT" or "NATIONAL") return "FED";
            if (taxType is "PST" or "QST" or "PROVINCIAL" or "STATE" or "QUEBEC") return provincialAuth;
            if (!string.IsNullOrEmpty(tax.RatePercent) && decimal.TryParse(tax.RatePercent, out decimal rp))
                return rp >= 4 && rp <= 6 ? "FED" : provincialAuth;
            if (tax.TaxRate != null)
                return tax.TaxRate.Value >= 0.04m && tax.TaxRate.Value <= 0.06m ? "FED" : provincialAuth;
            return "FED";
        }

        private static readonly HashSet<string> KnownTaxJurisdictions =
            ["HON", "HON1", "FED", "PQ", "BC", "MB", "SK"];

        private static bool AllTaxesHaveKnownJurisdiction(RetailEvent retailEvent)
        {
            var taxes = (retailEvent.Transaction?.Items ?? [])
                .SelectMany(item => item.Taxes ?? [])
                .Where(tax => tax.TaxAmount?.Value != null)
                .ToList();
            return taxes.Count > 0 && taxes.All(tax =>
                KnownTaxJurisdictions.Contains(tax.Jurisdiction?.Region?.Trim().ToUpperInvariant() ?? ""));
        }

        private string MapTaxAuthToLineType(string taxAuthCode)
        {
            string code = taxAuthCode.Trim().ToUpper();
            return code switch
            {
                "BC"   => "XR", // BC PST
                "FED"  => "XG", // Goods and Services Tax (GST)
                "HNB"  => "XN", // HST New Brunswick
                "HNF"  => "XF", // HST Newfoundland
                "HNS"  => "XV", // HST Nova Scotia
                "HON"  => "XH", // HST Ontario
                "HON1" => "XI", // HST Partial Ontario
                "HPE"  => "XP", // HST Prince Edward Island
                "MB"   => "XM", // Manitoba PST
                "PQ"   => "XQ", // Quebec Provincial Tax
                "SK"   => "XS", // Saskatchewan PST
                _      => "XH"  // Default to HST Ontario
            };
        }

        private string MapTransTypeSLFTTP(string input, bool hasEmployeeDiscount)
        {
            // Employee sales get SLFTTP = "04" (when SLFPVC = EMP)
            if (input == "SALE" && hasEmployeeDiscount)
                return "04";

            return input switch
            {
                "SALE" => "01",          // Regular sale (no employee discount)
                "RETURN" => "11",        // Return transactions
                "EXCHANGE" => "11",      // Exchange return leg: a return with receipt (MIM-11664)
                "ADJUSTMENT" => "11",    // Price adjustment: return + re-sale in one transaction; TTP stays 11 on every line
                "AR_PAYMENT" => "43",    // AR Payment
                "VOID" => "87",          // Current transaction void
                "POST_VOID" => "88",     // Post void transaction
                _ => LogAndDefault($"⚠ MapTransTypeSLFTTP: unrecognised transactionType '{input}', defaulting to '01'", "01")
            };
        }

        private string MapTransTypeSLFLNT(string input, bool hasEmployeeDiscount, bool hasGiftCardTender, bool hasCustomerId)
        {
            // Handle SALE transactions (SLFTTP = 01 or 04)
            if (input == "SALE")
            {
                // Employee sales (PVCode = EMP) → SLFLNT = "04"
                if (hasEmployeeDiscount)
                    return "04";

                // Gift card activation → SLFLNT = "45"
                if (hasGiftCardTender)
                    return "45";

                // Regular trade (Customer ID exists) → SLFLNT = "02"
                if (hasCustomerId)
                    return "02";

                // Regular sales (no Customer ID) → SLFLNT = "01"
                return "01";
            }

            // Handle RETURN transactions and the exchange return leg (SLFTTP = 11)
            if (IsReturnTransactionType(input))
            {
                // Return in gift card → SLFLNT = "45"
                if (hasGiftCardTender)
                    return "45";

                // Trade return (Customer ID exists) → SLFLNT = "12"
                if (hasCustomerId)
                    return "12";

                // Regular return (no Customer ID) → SLFLNT = "11"
                return "11";
            }

            // Price adjustment (SLFTTP = 11): the transaction-level default is the return line's
            // "11"; sale-shaped items are overridden to "01" per item in the mapping loop.
            if (input == "ADJUSTMENT")
                return "11";

            // Current transaction void (SLFTTP = 87) → SLFLNT = "87"
            if (input == "VOID")
                return "87";

            // Post void transaction (SLFTTP = 88) → SLFLNT = "01"
            if (input == "POST_VOID")
                return "01";

            // Default to regular sale
            SimpleLogger.LogWarning($"⚠ MapTransTypeSLFLNT: unrecognised transactionType '{input}', defaulting to '01'");
            return "01";
    }


    public RetailEvent ReadRecordSetFromString(string datain)
    {
        try
        {
            string jsonContent = datain;
            var retailEvent = JsonSerializer.Deserialize<RetailEvent>(jsonContent);
            // Fix for CS9035: Always set required Transaction property
            return retailEvent ?? new RetailEvent { Transaction = new Transaction { Items = new List<TransactionItem>(), Totals = new Totals() } };
        }
        catch (JsonException ex)
        {
            SimpleLogger.LogError($"JSON parsing error: {ex.Message}");
            throw;
        }
    }
}
