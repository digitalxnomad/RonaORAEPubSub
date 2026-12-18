# RonaORAEPubSub

A high-throughput Google Cloud Pub/Sub application for processing retail transaction events. This project receives retail events from Google Cloud Pub/Sub, transforms them into a structured format for database insertion, and publishes the results back to a topic.

## Project Overview

The main component is **PubSubApp** — the Pub/Sub application that subscribes to retail events,
transforms them, and publishes responses. To map a single file by hand, use its test mode:
`dotnet run --test <json-file-path>` (see [samples/README.md](samples/README.md)).

## Architecture

The application follows this workflow:

1. **Subscribe** - Listens to Google Cloud Pub/Sub subscription for retail transaction events
2. **Transform** - Converts `RetailEvent` JSON into `RecordSet` format (OrderRecord + TenderRecord)
3. **Publish** - Sends transformed data back to a Pub/Sub topic for downstream processing

## Project Structure

```
RonaORAEPubSub/
├── RonaORAEPubSub.sln                # Solution (4 projects)
├── PubSubApp/                        # Main Pub/Sub subscriber + ORAE→RecordSet transform
│   ├── Program.cs                    # Entry point (subscriber loop + --test mode)
│   ├── RetailEventMapper.cs          # ORAE RetailEvent → RecordSet (SDISLF/SDITNF) mapping
│   ├── Logging.cs                    # Simple file-based logging
│   ├── appsettings.json              # Configuration (ProjectId, TopicId, SubscriptionId)
│   ├── Models/                       # RetailEvent, RecordSet, OrderRecord, TenderRecord, …
│   └── Validation/                   # OraeValidator, RecordSetValidator
├── PubSubApp.Tests/                  # Regression suite over samples/ (dotnet test)
├── TestPublisher/                    # Publishes test messages to the topic
├── TransactionReport/                # Reporting utility
├── samples/                          # Example ORAE inputs + expected outputs (see samples/README.md)
├── docs/                             # Specs, mapping docs, change reports, overviews
└── build.bat                         # Build helper script
```

## Data Models

### Input: RetailEvent
Retail transaction event from Google Cloud Pub/Sub containing:

**Event Metadata:**
- schemaVersion (e.g., "2.0.0")
- messageType (e.g., "RetailEvent")
- eventType (e.g., "ORIGINAL")
- eventCategory (e.g., "TRANSACTION")
- eventSubType (e.g., "transactionSale")
- eventId (unique transaction identifier)
- occurredAt (transaction timestamp)
- ingestedAt (ingestion timestamp)

**Business Context:**
- businessDay (business date)
- store (storeId, timeZone, currency, taxArea)
- workstation (registerId, type, sequenceNumber)
- channel (e.g., "STORE")
- fulfillment (e.g., "CARRYOUT")

**Actor (Root Level):** ✨ NEW
- actor.cashier.loginId (cashier login identifier for ACO transactions)
- actor.customer.customerIdToken (customer number for SLFNUM) ✨ NEW

**Transaction Details:**
- transactionType (SALE, RETURN, VOID, etc.)
- items[] (line items with SKU, quantity, pricing)
  - Quantity supports random weight items (randomWeight, tareWeight)
  - Pricing includes unitPrice and extendedPrice
  - **Taxes[] (item-level tax details)** ✨ NEW
    - taxType, taxCategory (PST/GST/HST/QST/Municipal)
    - taxRate (decimal percentage)
    - taxAmount (currency amount)
    - taxAuthority (jurisdiction code)
    - taxCode (rate code)
    - taxExempt (boolean flag)
    - exemptReason (exemption description)
    - **jurisdiction** ✨ NEW (country, region, locality, authorityId, authorityName)
- tenders[] (payment methods: CASH, CARD, etc.)
  - tenderId, method, amount
  - card.scheme, card.last4, card.authCode ✨
  - card.emv.tags.magStrip (mag stripe flag) ✨ NEW
- totals (gross, discounts, tax, net, tendered, changeDue)

### Output: RecordSet
Structured format for database insertion:

#### OrderRecord (RIMSLF)
Line item details with 70+ fields including:
- Transaction information (type, date, time, register)
- Product details (SKU, quantity, pricing)
- Discounts and promotions
- **Tax information (4 tax levels, exemptions)** ✨ ENHANCED
  - Province-aware tax flag logic (Ontario: SLFTX2=N, SLFTX3=Y for HST)
  - Tax authority codes (HON for 13% HST, HON1 for 5% GST)
  - Item-level tax parsing with fallback to transaction-level
  - Tax exemption tracking (TaxExemptId1, TaxExemptId2)
- Customer information
- **EPP (Extended Protection Plan) tracking** ✨ NEW
  - SLFZIP field includes EPP eligibility digit (0-9)
  - EPP detection by SKU/description patterns
  - Coverage tracking (single item vs multi-item)
- Sales person tracking
- Original transaction references

**Required Fields:**
- `SLFTTP` (Transaction Type) - 2 chars
- `SLFLNT` (Line Type) - 2 chars (includes **"XH" for tax line items** ✨)
- `SLFTDT` (Transaction Date) - YYMMDD format (6 chars)
- `SLFTTM` (Transaction Time) - HHMMSS format (6 chars)

#### TenderRecord (RIMTNF)
Payment/tender information with 30+ fields including:
- Transaction identification
- Payment method details (fund code)
- Credit/debit card information
  - **TNFCCD**: Last4 padded LEFT with asterisks (e.g., `************1234`) ✨
  - **TNFAUT**: Authorization code
  - **TNFMSR**: Mag stripe flag from EMV tags ✨ NEW
  - **TNFRDC**: Always blank ✨
  - **TNFRDS**: Blank for credit/debit/flexiti, otherwise TenderId ✨
- Gift card tracking
- Employee sale identification
- Customer/member information
- eReceipt email capture
- Payment hash for security
- Poll and create timestamps

**Required Fields:**
- `TNFTDT` (Transaction Date) - YYMMDD format (6 chars)
- `TNFTTM` (Transaction Time) - HHMMSS format (6 chars)

### Schema Validation
All fields include:
- **StringLength validation** for fixed-length fields ✨ ENHANCED
  - Blank/empty fields can be zero length or properly padded
  - Non-blank fields must match exact length (MinimumLength == MaxLength)
  - Reflection-based validation inspects all properties with StringLength attributes
  - Detailed error messages with field names and actual vs expected lengths
- **Range validation** for numeric fields
- **JsonPropertyName** attributes for proper serialization
- **Nullable types** for optional fields

## Tax Logic ✨ NEW

### Item-Level Tax Parsing
The application now supports comprehensive item-level tax parsing from ORAE v2.0.0:

- **TaxDetail Class**: Captures granular tax information per line item
  - `taxType`, `taxCategory` (PST/GST/HST/QST/Municipal)
  - `taxRate` (decimal percentage, e.g., 0.13 for 13%)
  - `taxAmount` (currency amount)
  - `taxAuthority` (jurisdiction code)
  - `taxCode` (rate code)
  - `taxExempt` (boolean flag)
  - `exemptReason` (exemption description)

### Jurisdiction-Aware Tax Logic

Each item tax is classified by **its own `jurisdiction.region`**, not by the store's province.
That matters for cross-region transactions — returning a Quebec purchase at an Ontario store must
still report Quebec's taxes as Quebec's.

**Charged-tax flags on SKU lines (`SLFTX1`–`SLFTX4`):**

| Tax jurisdiction | Flag set | Meaning |
|------------------|----------|---------|
| `PQ`, `BC`, `MB`, `SK` | `SLFTX1=Y` | Provincial sales tax (PST/QST) |
| `FED` | `SLFTX2=Y` | Federal GST |
| `HON` | `SLFTX3=Y` | Ontario full HST (13%) |
| `HON1` | `SLFTX4=Y` | Ontario partial HST (5%) |
| `HNB`, `HNF`, `HNS`, `HPE` | `SLFTX1=Y`, `SLFTX2=Y` | Atlantic HST (harmonized) |

A tax carrying no recognised region falls back to the store province's historical heuristics
(rate split in Ontario, tax-type switch elsewhere). A manually exempted tax marks its own flag —
`"O"` for a First Nation programme, `"E"` otherwise — except in Ontario, which records it on
`SLFTX3`. See the v1.0.109 and v1.0.90 entries.

**Tax line items** carry `SLFTX1-4 = N`; the flags describe the SKU, not the tax record.

### Tax Line Consolidation

One aggregate tax line is emitted **per jurisdiction present in the transaction**, each under its
own authority and line type:

| Store province | Typical lines |
|----------------|---------------|
| Ontario | `XH` (HON) and/or `XI` (HON1) |
| Quebec | `XG` (FED) + `XQ` (PQ) |
| BC / MB / SK | `XG` (FED) + `XR` / `XM` / `XS` |
| Alberta | `XG` (FED) only |
| Cross-region | Whatever jurisdictions appear — e.g. `XH` + `XG` + `XQ` |

`ExtendedValue` / `ItemSellPrice` hold that jurisdiction's total across all SKUs. Provinces
outside the sets above (Atlantic HST) still emit per-item tax records. When the event has no
`businessContext.store.taxArea`, the lines are still built per jurisdiction as long as every tax
names a known `jurisdiction.region`; otherwise they fall back to per-item records.

### Tax Line Item Fields

Every aggregate tax line carries:

- **LineType (`SLFLNT`)**: From the jurisdiction, via TBLFLD TAXTXC mapping — `XH` (HON), `XI` (HON1), `XG` (FED), `XQ` (PQ), `XR`/`XM`/`XS` (BC/MB/SK)
- **Tax Authority (`SLFACD`)**: The jurisdiction the line aggregates
- **Tax Rate Code (`SLFTCD`)**: From `taxes.taxCode` for that jurisdiction (e.g. `HST`, `GST`, `PST`)
- **Tax Flags**: Always `SLFTX1-4 = N` — the flags belong on the SKU line
- **ExtendedValue (`SLFEXT`)**: That jurisdiction's total across all SKUs, as a **positive** value; a negative net (a return, or an adjustment refunding more than it re-sells) is signalled by `SLFEXN = "-"`
- **Sequence**: Its own sequence number, after all item lines

**Example Ontario Transaction Structure:**
```
OrderRecords:
  [1] Item 1 - SLFLNT="01", SLFTX2="N", SLFTX3="Y", SLFACD="", SLFTCD="", SLFEXT="$50.00"
  [2] Item 2 - SLFLNT="01", SLFTX2="N", SLFTX3="Y", SLFACD="", SLFTCD="", SLFEXT="$30.00"
  [3] Tax    - SLFLNT="XH", SLFACD="ON", SLFTCD="HST13", SLFEXT="$10.40" (combined)
```

**Example Non-Ontario Transaction Structure:**
```
OrderRecords:
  [1] Item 1 - SLFLNT="01", SLFTX1="Y", SLFACD="", SLFTCD="", SLFEXT="$50.00"
  [2] Tax    - SLFLNT="XR", SLFACD="BC", SLFTCD="PST07", SLFEXT="$6.50" (item 1 tax)
  [3] Item 2 - SLFLNT="01", SLFTX1="Y", SLFACD="", SLFTCD="", SLFEXT="$30.00"
  [4] Tax    - SLFLNT="XR", SLFACD="BC", SLFTCD="PST07", SLFEXT="$3.90" (item 2 tax)
```

## EPP (Extended Protection Plan) ✨ NEW

### EPP Detection
The application detects EPP items using:
- **Item attribute**: `x-epp-coverage-identifier` in `transaction.items[i].attributes`

### EPP Eligibility Tracking (SLFZIP)
The last digit of the `SLFZIP` field indicates EPP eligibility:

| Digit | Meaning |
|-------|---------|
| 0 | EPP not eligible for this SKU |
| 1 | EPP covering single item is included |
| 2 | EPP covering multiple items is included |
| 3 | EPP requested but denied |
| 9 | This line item IS the EPP |

**Format**: `SLFZIP = "         X"` (9 spaces + digit)

### EPP Business Logic
- `IsEPPItem()`: Detects EPP items by SKU/description
- `IsSKUEligibleForEPP()`: Checks if SKU can have EPP coverage
- `DetermineEPPCoveredItemCount()`: Counts items covered by EPP
- `DetermineEPPEligibility()`: Returns appropriate digit (0-9)

## Configuration

Edit `PubSubApp/appsettings.json`:

```json
{
  "PubSubConfiguration": {
    "ProjectId": "your-gcp-project-id",
    "TopicId": "transaction-tree-output",
    "SubscriptionId": "transaction-tree-input"
  }
}
```

### Available Environments

- **Sandbox**: `prj-n-mime-app-f41w`
- **Development**: `prj-d-mime-app-tt3x`

## Prerequisites

- .NET 9.0 SDK
- Google Cloud credentials configured
- Access to Google Cloud Pub/Sub topics and subscriptions

## Building

### Using build.bat
```bash
build.bat
```

### Manual build
```bash
cd PubSubApp
dotnet restore
dotnet build
```

## Running

```bash
cd PubSubApp
dotnet run
```

The application will:
1. Initialize publisher and subscriber
2. Start listening for messages
3. Process incoming retail events
4. Transform and publish responses
5. Log all operations to `c:\opt\transactiontree\pubsub\log\pubsub_<projectId>.log`

## Dependencies

- Google.Cloud.PubSub.V1 (3.27.0)
- Microsoft.Extensions.Configuration (9.0.0)
- Microsoft.Extensions.Configuration.Json (9.0.0)
- Microsoft.Extensions.Configuration.Binder (9.0.0)
- Serilog (4.3.0)
- System.ComponentModel.DataAnnotations (built-in)
- System.Linq (built-in)
- System.Reflection (built-in) ✨ NEW - For field validation

## Logging

Logs are written to:
- Console output
- File: `c:\opt\transactiontree\pubsub\log\pubsub_<projectId>.log`

Log entries include:
- Message receipt acknowledgments
- Data transformation details
- Published response IDs
- Error messages and exceptions

## Transaction Type Mapping

### SLFTTP (Transaction Type) Codes
| Input Type      | Code | Description        |
|-----------------|------|--------------------|
| SALE            | 01   | Regular Sale       |
| SALE (Employee) | 04   | Employee Sale      |
| RETURN          | 11   | Return             |
| AR_PAYMENT      | 43   | AR Payment         |
| VOID            | 87   | Current Void       |
| POST_VOID       | 88   | Post Void          |

### SLFLNT (Line Type) Codes
| Input Type                     | Code   | Description              |
|--------------------------------|--------|--------------------------|
| SALE                           | 01     | Regular Sale             |
| SALE (Customer)                | 02     | Customer Sale            |
| SALE (Employee)                | 04     | Employee Sale            |
| RETURN                         | 11     | Regular Return           |
| RETURN (Customer)              | 12     | Customer Return          |
| SALE/RETURN (Gift Card)        | 45     | Gift Card Transaction    |
| VOID                           | 87     | Current Void             |
| POST_VOID                      | 01     | Post Void                |
| **TAX LINE (TBLFLD TAXTXC)** ✨ | **varies** | **Tax Record** (auto-generated) |

### Tax Line Type Mapping (TBLFLD TAXTXC) ✨ NEW
| Tax Authority | Line Type | Description          |
|---------------|-----------|----------------------|
| BC            | XR        | British Columbia     |
| FED           | XG        | Federal GST          |
| HNB           | XN        | New Brunswick HST    |
| HNF           | XF        | Newfoundland HST     |
| HNS           | XV        | Nova Scotia HST      |
| HON           | XH        | Ontario HST          |
| HON1          | XI        | Ontario GST Portion  |
| HPE           | XP        | PEI HST              |
| MB            | XM        | Manitoba PST         |
| PQ            | XQ        | Quebec QST           |
| SK            | XS        | Saskatchewan PST     |
| (default)     | XH        | Default              |

### Tender Fund Codes (TNFFCD)
| Method            | Code | Description         |
|-------------------|------|---------------------|
| CASH              | CA   | Cash                |
| CHECK/CHEQUE      | CH   | Check               |
| DEBIT/DEBIT_CARD  | DC   | Debit Card          |
| VISA              | VI   | Visa Credit Card    |
| MASTERCARD        | MA   | Mastercard          |
| AMEX              | AX   | American Express    |
| GIFT_CARD         | PG   | Gift Card           |
| COUPON            | CP   | Coupon              |
| FLEXITI           | FX   | Flexiti Financing   |
| WEB_SALE          | PL   | PayLater            |
| PENNY_ROUNDING    | PR   | Penny Rounding      |
| CHANGE            | ZZ   | Change              |
| EXTENDED          | LC   | Extended            |

## Version History

### v1.0.125 (12/17/26) ✨ Current
**Tax lines: events without a store tax area are grouped by each tax's own jurisdiction, so QC GST + QST no longer collapse into one `XH` line.**
- 🔧 **No `businessContext.store.taxArea`** left the province unknown, so the mapper fell back to one per-item tax line. A QC item's GST and QST were summed under the first tax's authority (`FED`/`GST`) and defaulted to `XH` (HST Ontario). MMS's trace found 3 of these (stores 83224, 83010 and 41040; e.g. 83224 Web Tendering refund, 11/30: `XH` FED/GST 5.09-).
- ✨ When every tax carries a known `jurisdiction.region` (`FED`, `PQ`, `BC`, `MB`, `SK`, `HON`, `HON1`), tax lines are built per jurisdiction as for a known province. That refund now writes `XG` FED/GST 1.70- and `XQ` PQ/PST 3.39-.
- ℹ️ Events with a `taxArea`, events where any tax lacks a region, and Atlantic HST (`HNB`/`HNF`/`HNS`/`HPE`, per-item as before) map as before. No existing sample baseline changed.
- ✨ New sample `samples/Tax Jurisdiction/wt_refund_qc_no_taxarea.json` with baseline; new tests in `PubSubApp.Tests/TaxJurisdictionTests.cs`.

### v1.0.124 (12/03/26)
**Void payment: every RIMSLF line of a voided return carries `SLFRFD` `void payment` (MIM-11904).**
- ✨ **A return (`RETURN`/`RETURN_WITH_RECEIPT`) whose `order.externalIds` has `TACTILL`/`VOID PAYMENT`** gets `SLFRFD` = `void payment`, padded to 16, on every RIMSLF line: SKU, eco fee and tax lines. It also replaces any SODA / Endless Aisle / Web Tendering reference on that transaction.
- ℹ️ Everything else maps as a return with receipt (`SLFTTP`/`SLFLNT` 11, `TNFTTP` 11 with the negative amount, as on MIM-10613). RIMTNF is unchanged.
- ℹ️ A return without the marker, and a sale that carries it, keep today's `SLFRFD`.
- ✨ New sample `samples/Void Payment/void_payment_return.json` (store 41100, 12/03) with baseline; new tests in `PubSubApp.Tests/VoidPaymentTests.cs`.

### v1.0.123 (12/01/26)
**Exchanges: the return leg maps as a return with receipt and the sale leg carries the return's MMS ID in `SLFRFD` (MIM-11664).**
- 🔧 **Return leg (`transactionType` `EXCHANGE`)** maps exactly like a return with receipt: `SLFTTP`/`SLFLNT` 11, `SLFQTN` `-`, `SLFRSN` `RRT0` + reason, original-transaction fields from `references.originalEvent`, `TNFTTP` 11. It used to fall through to the sale default (`SLFTTP` 01) with a warning.
- ✨ **Sale leg (`SALE` + `order.externalIds` `TACTILL`/`EXCHANGE`)**: the SKU line's `SLFRFD` = the `MMS` entry of `references.correlationIds` (the return leg's store + register + transaction, e.g. `617000850507`), padded to 16. Eco fee and tax lines stay blank.
- ℹ️ RIMTNF unchanged: both legs pass their MI and balance tenders through as sent.
- ℹ️ An `EXCHANGE` without `EXCHANGE_WITH_RECEIPT` (out of scope) logs a warning and maps as a return.
- ✨ New samples `samples/Exchanges/` (store 170, 11/30) with baselines; new tests in `PubSubApp.Tests/ExchangeTests.cs`.

### v1.0.122 (11/23/26)
**Price adjustment: the return leg uses return reason `RRT02010` and the sale leg maps as a price override (TACO-75).**
- 🔧 **Return leg (`SLFLNT` 11) `SLFRSN` = `RRT02010`** on every price adjustment. It used to be `POV0` + `return.reason`, but that reason is a price-override code (e.g. 1502 Price Match), which is not valid on a return line. WDRTRC 2010 = "Price".
- 🔧 **Sale leg (`SLFLNT` 01) maps like a price override:**
  - `SLFPVC`/`SLFREF` = `OVD`/`OVR` (the payload sends `REG:ORG`).
  - `SLFORG`/`SLFORT` = the price returned on the partner leg; `SLFOVR` = the adjusted price.
  - `SLFADC` = `####` and `SLFADP` = the adjusted price.
  - `SLFRSN` stays `POV0` + reason.
  - The original-transaction fields `SLFOST`/`SLFOTS`/`SLFOTD`/`SLFOTR`/`SLFOTT` are zeros.
- ℹ️ Unchanged: `SLFTTP` 11 on both legs, `SLFSEL`/`SLFEXT`, the return leg's original-transaction reference, eco fee and tax lines, RIMTNF.
- ✨ Updated the 7 adjustment baselines; new tests in `PubSubApp.Tests/PriceAdjustmentTests.cs`.

### v1.0.121 (11/16/26)
**Void gift card writes `TNFTTP` 11 and `TNFAUT` = the tender amount on both tender lines (MIM-11789).**
- ✨ **New detection** - `order.externalIds[]` containing system `TACTILL` with id `VOID_GC_ORDER` marks a void gift card (one transaction that debits a gift card and credits the same amount back; no SKU lines).
- ✨ **Both RIMTNF lines** get `TNFTTP` = `11`, and `TNFAUT` = that line's own amount as 6 digits (sign stays in `TNFAMN`). For the sample (store 41100, register 36, sequence 20) the credit line, whose auth code is `000000`, is written with `TNFAUT` `004500` and `TNFTTP` `11`.
- ℹ️ Unchanged: RIMSLF (no sales lines), `TNFFCD` and the rest of the gift-card tender layout, and every other transaction type.
- ℹ️ A tender of $10,000.00 or more cannot fit the 6-digit `TNFAUT`; it is clamped to `999999` and logged at Error level (same rule as gift card activation).
- ✨ New regression sample `samples/Void GC/void_gc_order.json` and tests in `PubSubApp.Tests/VoidGiftCardTests.cs`.

### v1.0.120 (11/03/26)
**First Nation keeps `SLFTE1` / `SLFTE2` / `SLFTEN` on every SKU line (MIM-11645).**
- 🔧 **The v1.0.119 per-SKU rule no longer applies to `FIRST_NATION` / `FIRST_NATION_PARTIAL`** - sales audit expects a First Nation transaction's exemption IDs on all of its SKU lines, the same as `SLFTEN`, including lines whose `SLFTX1`/`SLFTX2` is `N`. Blank IDs on those lines could raise TTX 00412. BC First Nation and QC Kahnawake are back to their v1.0.118 output.
- ℹ️ Unchanged: other programs outside Ontario keep the MIM-11567 per-SKU rule (PST-only, GST-only, Provincial Government). Ontario and the TX flags are unchanged.
- ✨ New regression sample `samples/Tax Exemptions/bc_fn_te_every_sku_line.json` (a BC First Nation SKU with no tax lines still carries TE1 and TEN).

### v1.0.119 (10/27/26)
**`SLFTE1` / `SLFTE2` only on SKUs whose matching tax is exempted (MIM-11567).**
- 🔧 **Exemption IDs follow each SKU's own tax** - outside Ontario (QC, BC, AB, MB, SK), `SLFTE1` (PST/QST ID) is sent only when that SKU has a provincial tax with `status = A`, and `SLFTE2` (GST ID) only when it has a GST tax with `status = A`. These are the same taxes that set `SLFTX1`/`SLFTX2`. Previously both were copied onto every SKU line of the transaction.
- ℹ️ Unchanged: Ontario (TE1/TE2 on every SKU line), `SLFTEN`, the TX flags, non-SKU lines, and RIMTNF.

  | Scenario | SKU | Exempted tax | TE1 | TE2 |
  |----------|-----|--------------|-----|-----|
  | BC PST-only (`FIN 456`) | mask, hammer | PST | FIN 456 | blank |
  | BC PST-only | other SKUs | none | blank (was FIN 456) | blank |
  | MB GST-only (`GST exempt`) | hammer, water | GST | blank | GST exempt |
  | MB GST-only | mask (no GST line) | none | blank | blank (was GST exempt) |

### v1.0.118 (10/26/26)
**First Nation outside Ontario marks the waived tax `D`, not `O` (MIM-11551).**
- 🔧 **`O` is Ontario-only** - BC `FIRST_NATION` and QC `FIRST_NATION_PARTIAL` (and First Nation in any other province on the waived-tax path: AB, MB, SK) now print `D` on the flag of the exempted tax. MIM-10984 had them print `O`.
- ℹ️ Unchanged: Ontario First Nation (`SLFTX3 = O`, MIM-10106), PST-only / GST-only (`E`), `SLFTX3`/`SLFTX4` = `N` for these provinces, TE1/TE2/TEN, and RIMTNF.

  | Scenario | SLFTX1 | SLFTX2 | SLFTX3 | SLFTX4 |
  |----------|--------|--------|--------|--------|
  | BC First Nation (GST + PST off) | D (was O) | D (was O) | N | N |
  | QC Kahnawake (QST off, GST on) | D (was O) | Y | N | N |
  | ON First Nation | N | N | O | Y |

### v1.0.117 (10/23/26)
**AB Provincial Government (GST only) reports the certificate in `SLFTE2` (MIM-11517).**
- ✨ **AB `PROVINCIAL_GOVERNMENT`: `SLFTE2` ← `taxExemption.certificateId`** - Order Service will send `certificateId = "GST exempt"` for these sales (MIM-11513), and it follows the same GST-only rule as MB/SK (MIM-11502). `SLFTE1` and `SLFTEN` stay blank. Previously AB filled `SLFTE2` from `x-tax-exemption-band`, which other AB programs still do.
- ℹ️ Detection is province + program only (`taxArea = AB`, `program = PROVINCIAL_GOVERNMENT`), matching MB/SK; `authority` is not checked.
- ✨ New regression sample `samples/Tax Exemptions/ab_exempt_provincial_government_gst_exempt.json`. The existing `ab_exempt_provincial_government.json` (no certificateId) is unchanged.

### v1.0.116 (10/22/26)
**MB/SK Provincial Government (GST only) reports the certificate in `SLFTE2`, not `SLFTE1` (MIM-11502).**
- 🔧 **MB/SK `PROVINCIAL_GOVERNMENT`: `SLFTE2` ← `taxExemption.certificateId`, `SLFTE1` and `SLFTEN` blank** - Grace's updated rule distinguishes the GST-only exemption from the PST-only ones by which field carries the certificate. Previously (MIM-11162) every MB/SK exemption put it in `SLFTE1`.
- 🔧 **MB/SK PST-only programs keep `SLFTE1` ← certificateId, and `SLFTE2` / `SLFTEN` are now always blank** - matching the ticket's summary table. Before, a payload that happened to carry `x-tax-exemption-band` / `x-tax-exemption-customerName` would have filled them through the default branch.
- ✨ New regression samples in `samples/Tax Exemptions/`: `mb_exempt_provincial_government.json`, `sk_exempt_provincial_government.json`, `sk_exempt_pst_only.json`.

  | MB / SK exemption type | `SLFTE1` | `SLFTE2` | `SLFTEN` |
  |------------------------|----------|----------|----------|
  | PST only (all PST types) | certificateId | blank | blank |
  | GST only (`PROVINCIAL_GOVERNMENT`) | blank (was certificateId) | certificateId (was blank) | blank |

### v1.0.115 (10/22/26)
**First Nation exemptions identify the customer in `SLFTEN`: BC band name moves out of `SLFTE2` (MIM-11473), QC Kahnawake reports the customer name (MIM-11421).**
- 🔧 **BC `FIRST_NATION`: `SLFTE2` is always blank, `SLFTEN` = customer name or band name** - sales audit (Grace, 10/20) keys First Nation exemptions off `SLFTEN`, so the band name v1.0.113 put in `SLFTE2` now goes to `SLFTEN` instead. `SLFTEN` ← `x-tax-exemption-customerName`, falling back to `x-tax-exemption-bandName` when no customer name was entered. `SLFTE1` is unchanged.
- ✨ **QC `FIRST_NATION_PARTIAL` (Kahnawake): `SLFTEN` ← `x-tax-exemption-customerName`** - previously blank for every QC exemption. Other QC programs still leave it blank.
- ✨ New regression sample `samples/Tax Exemptions/bc_fn_customer_and_band_name.json` (both names present → customer name wins).

  | BC FIRST_NATION, cashier enters | `SLFTE1` | `SLFTE2` | `SLFTEN` |
  |---------------------------------|----------|----------|----------|
  | Customer Name + Band # | Band # | blank | Customer Name |
  | Customer Name + Registration # | Registration # | blank | Customer Name |
  | Band Name + Band # | Band # | blank (was Band Name) | Band Name (was blank) |
  | Band Name + Registration # | Registration # | blank (was Band Name) | Band Name (was blank) |

### v1.0.114 (10/20/26)
**Eco fee `SLFEXT` is always `SLFSEL` × quantity (MIM-10222 follow-up).**
- 🔧 **`SLFEXT` is rebuilt from the unit fee** - MMS (Grace, 10/19) requires the extended eco fee to equal the unit eco fee times quantity. v1.0.112 copied `fee.amount` into `SLFEXT`, so a fee that didn't divide evenly left the two a cent apart. `SLFEXT` is now `round(SLFSEL × |quantity|)`.
- ℹ️ Evenly divisible fees (the normal case) are unchanged. Only an uneven split moves: `1.00` over qty 3 → `SLFSEL` `0.33`, `SLFEXT` `0.99` (was `1.00`).

### v1.0.113 (10/15/26)
**BC First Nation (Purchase on Reserve) fills `SLFTE2` / `SLFTEN` (MIM-11378).**
- ✨ **BC `FIRST_NATION` reports band name and customer name** - `SLFTE2` ← `extensions.x-tax-exemption-bandName`, `SLFTEN` ← `extensions.x-tax-exemption-customerName`. `SLFTE1` stays `taxExemption.certificateId` (Registration # or Band #). Previously BC blanked both.
- ℹ️ `x-tax-exemption-bandName` is a new key being added upstream under MIM-11377; it is not the `x-tax-exemption-band` key ON/AB read. Until MIM-11377 ships, live payloads still put the band name in `x-tax-exemption-customerName`, so it lands in `SLFTEN`.
- ℹ️ Other BC exemption programs (e.g. `PST_ONLY`) are unchanged: `SLFTE2` / `SLFTEN` stay blank even when the extensions are present. TX flags are untouched (MIM-10984).
- ✨ New regression samples in `samples/Tax Exemptions/`: `bc_fn_{customer_name,band_name}_{registration,band_number}.json` and `bc_pst_only_with_names.json`.

  | Entered | `SLFTE1` | `SLFTE2` | `SLFTEN` |
  |---------|----------|----------|----------|
  | Customer Name + Registration # | Registration # | blank | Customer Name |
  | Customer Name + Band # | Band # | blank | Customer Name |
  | Band Name + Registration # | Registration # | Band Name | blank |
  | Band Name + Band # | Band # | Band Name | blank |

### v1.0.112 (10/14/26)
**Eco fee line `SLFSEL` is the per-unit fee, not the line total, when quantity > 1 (MIM-10222).**
- 🔧 **`SLFSEL` no longer repeats `SLFEXT`** - ORAE's `fee.amount` is the total for the line (qty 2 of SKU 241097 carries `9.00`), and the 83 line put that total into both `SLFSEL` and `SLFEXT`. `SLFSEL` is now `fee.amount ÷ |quantity|`; `SLFEXT` still carries the exact total.
- ℹ️ A fee that doesn't divide evenly rounds the unit fee to the cent (`1.00` over qty 3 → `SLFSEL` `0.33`, `SLFEXT` `1.00`). Quantity-1 lines are unchanged.
- ✨ New regression sample `samples/EcoFee Quantity/synthetic_sale_ecofee_qty.json` (qty 2 and qty 3 eco lines).

  | Qty | `fee.amount` | `SLFSEL` before | `SLFSEL` after | `SLFEXT` |
  |-----|--------------|-----------------|----------------|----------|
  | 1 | 4.50 | 4.50 | 4.50 | 4.50 |
  | 2 | 9.00 | 9.00 | 4.50 | 9.00 |
  | 3 | 1.00 | 1.00 | 0.33 | 1.00 |

### v1.0.111 (09/28/26)
**`SLFSPS` is the last 5 digits of the cashier's loginId — never the register (MIM-11158).**
- 🔧 **The register no longer overrides the cashier** - `SLFSPS` was set to `Workstation.RegisterID` whenever the register id started with `8`, on the assumption that meant self-checkout. But an ACO transaction rings on register 85 too, so every register-85 sale and return printed the till instead of the person: loginId `2` on register 85 emitted `00085`.
- 🔧 **A long loginId is truncated from the right, not the left** - `PadNumeric` truncates leading characters, so loginId `6006523` emitted `60065` where it should emit `06523`. The ticket calls this out explicitly ("do not use the first 5 digits"), and it was broken independently of the register bug — it affected register-06 and register-20 captures that the register heuristic never touched.
- ℹ️ Scope is ACO-wide, not Web Tendering. It surfaced on WT labs but the mapping is the same for any sale or return.

  | `registerId` | `loginId` | Before | After |
  |--------------|-----------|--------|-------|
  | 10 | `6005100` | `60051` | `05100` |
  | 10 | `6006523` | `60065` | `06523` |
  | 10 | `2` | `00002` | `00002` |
  | 85 | `6005100` | `00085` | `05100` |
  | 85 | `2` | `00085` | `00002` |
  | 85 | `6008615` | `00085` | `08615` |

- ⚠️ **41 baselines moved — the suite had been locking the defect in.** Every changed line across all 41 files is `SLFSPS` (272 lines; 136 records) and no other field moved anywhere, which is what confirms the blast radius. Roughly 30 are register-85 captures and 11 are register-06/20 captures carrying loginId `6006523`. Those baselines were wrong, which is why 186 passing tests never caught this.
- ✅ Teeth-checked: restoring the register heuristic fails exactly those 41 cases. All six of the ticket's acceptance criteria verified against the built binary.

### v1.0.110 (09/25/26)
**Web Tendering payments and refunds now present as line type `30` (MIM-10971).**
- ✨ **New `WEB_TENDERING` line type** - An in-store payment against, or refund of, a web order now emits `SLFLNT=30` so MMS/SODA see a web-tendered order rather than merchandise. Previously it fell through to plain merchandise and printed `SLFLNT=01` on a sale and `11` on a refund. Detected from `item.altIds` `type="sodaType"`, `value="WEB_TENDERING"` — the third sibling of the existing `SODA`→`30` and `ENDLESS_AISLE`→`42` branches, mutually exclusive with both.
- ✨ **`SLFORG` carries the money due** - From `pricing.priceOverride.overrideUnitPrice`, always emitted: zeros when nothing is due, which is the normal case on a fulfilment. A refund is pinned to `000000000` as the ticket specifies, even though the payload carries a negative override price there.
- ✨ **`SLFRFD` carries the SODA reference** - From `transaction.tenders[0].card.emv.tags.invoiceNumber`, which arrives as exactly the 15 digits the field wants (5-digit SODA store + 8-digit order + 2-digit sequence), so it pads to 16 with one trailing space rather than being composed from parts — the same shape as the Endless Aisle `SLFRFD`.
  - 🔧 `EmvTags` previously modelled only `magStrip`, so `invoiceNumber` was silently discarded at parse time.
- ℹ️ **Deliberately narrow.** The ticket scopes itself to those three RIMSLF fields and states everything else stays as it is, so unlike the SODA and Endless Aisle branches this one leaves SKU, quantity, tax flags, price vehicle and reason code on their normal merchandise mapping. `SLFTTP`/`TNFTTP` (`01` sale, `11` refund) and `TNFFCD`=`PL` already fell out of the standard handling and needed no new code.
- ✅ **5 new cases in `samples/Web Tendering/`**, 171 → 186 tests: a payment with money due, a deposit, a fulfilment with nothing due, a refund, and a SODA zero-ship refund kept as a control so the shared `30` line type cannot blur the two branches together.
  - ⚠️ **No existing baseline moved.** Nothing in the repo carried `WEB_TENDERING`, so the change is purely additive — which also means the defect had no test that could have caught it.
- ⚠️ **Open items** — three of the supplied fixture folders are empty (0-byte files), no capture mixes a Web Tendering line with ordinary merchandise, and `sodaRef` duplicates `invoiceNumber` in every capture so the ticket's source choice is unverifiable. See [docs/Open_Questions.md](docs/Open_Questions.md).

### v1.0.109 (09/22/26)
**Tax exemptions outside Ontario now mark the waived tax, not `SLFTX3` (MIM-10984).**
- ✨ **`SLFTX1`/`SLFTX2` carry the exemption marker in QC, AB and BC** - A tax flagged `status="A"` was waived at the register. It arrives zeroed, so the charged-tax loop left its flag at `N` and MMS could not tell a waived tax from one that never applied. The flag belonging to that tax is now overwritten with a letter instead:
  - **`"O"`** when `transaction.taxExemption.program` is `FIRST_NATION` or `FIRST_NATION_PARTIAL`
  - **`"E"`** for any other programme (`PST_ONLY`, `PROVINCIAL_GOVERNMENT`, …)
  - The flag is chosen from the waived tax's own `jurisdiction.region` — `FED` → `SLFTX2`, `PQ`/`BC`/`MB`/`SK` → `SLFTX1`. A SKU with no waived tax keeps `N`, so untaxed items on an exempt cart are unaffected.
- 🔧 **`SLFTX3` no longer prints `"O"` in QC, AB, BC, MB or SK** - The v1.0.90 rule was province-agnostic and set `SLFTX3="O"` everywhere. QC/AB/BC now print `SLFTX3="N"` and `SLFTX4="N"` in every case, as do MB and SK (see below). Ontario, the Atlantic HST provinces and any unrecognised `taxArea` are unchanged — the marker switch covers only the `FED` and provincial-PST buckets, so routing an Atlantic exemption through it would set no flag at all.
  - ⚠️ **MB and SK are an inference.** They are not named in MIM-10984 and have no capture; they follow BC because they are structurally identical to it. Recorded in [docs/Open_Questions.md](docs/Open_Questions.md).
  - ⚠️ **Ontario is deliberately untouched.** MIM-10106 is in production and encodes the same fact in `SLFTX3` regardless of which tax was waived. The live 07/13 capture still emits `SLFTX3="O"`, `SLFTX4="Y"` — it is now a committed baseline (`on_exempt_first_nation_partial`), so the two schemes cannot drift into each other.
- ✨ **`SLFTE1`/`SLFTE2`/`SLFTEN` are sourced per province** - Previously all three were filled from whatever the payload carried. A field with no role in a province is now blanked rather than populated opportunistically:

  | Province | `SLFTE1` | `SLFTE2` | `SLFTEN` |
  |----------|----------|----------|----------|
  | ON | `taxExemption.certificateId` | `x-tax-exemption-band` | `x-tax-exemption-customerName` |
  | QC, BC | `taxExemption.certificateId` | *(blank)* | *(blank)* |
  | AB | *(blank)* | `x-tax-exemption-band` | *(blank)* |

  - 🔧 Quebec stopped emitting `SLFTEN`, which had been carrying the customer name. Ontario is unchanged.
- ✅ **First regression coverage for tax exemptions** — 10 cases in `samples/Tax Exemptions/`, 141 → 171 tests. The `SLFTX3="O"` path had none before, in any province, including the shipped Ontario rule. Alberta had no coverage of any kind.
  - Nine cases are real captures (QC/BC/AB/ON, plus QC and BC returns of an exempt sale and a non-exempt AB control). One is synthetic: `bc_exempt_first_nation_synthetic`, covering BC `FIRST_NATION` (`SLFTX1="O"` *and* `SLFTX2="O"`) — the only rule branch with no real payload.
- ⚠️ **Two fields cannot be satisfied with the payloads supplied** — `SLFTE2` for AB and `SLFTE1` for BC are both specified as "cannot be blank", but no AB capture carries `x-tax-exemption-band` and no BC capture carries a `certificateId`. The mapping is in place and fills them the moment the source appears. See [docs/Open_Questions.md](docs/Open_Questions.md).

### v1.0.108 (08/26/26)
**Version marker — no mapping changes.**
- ℹ️ **No behaviour change.** Output is byte-for-byte identical to v1.0.107 for every sample; all 141 regression tests pass unchanged. This bump marks a build, it does not carry a fix.
- 📄 Version strings aligned across `PubSubApp.csproj` and every `docs/` header stamp.

### v1.0.107 (08/26/26)
**`SLFORT` on Endless Aisle sale lines:**
- 🔧 **`SLFORT` now carries the web order total on an EA sale** - It printed `000000000`. The field normally mirrors `SLFORG` from `originalUnitPrice`, and the EA sale capture sends `0.00` there — the same reason `SLFORG` itself needed overriding in v1.0.103. The EA block set `SLFORG`/`SLFSEL`/`SLFEXT` but not `SLFORT`; it now sets all four to the same absolute total.
- ℹ️ **EA refunds were already correct by coincidence** - That capture sends `originalUnitPrice: -500.00`, so `SLFORT` happened to land on the right value. It is now set explicitly rather than inherited, and its baseline is byte-for-byte unchanged.
- ✨ Reported by RONA QA; only the `ea_sale` baseline moved, by that one field.

### v1.0.106 (08/18/26)
**Version marker — no mapping changes.**
- ℹ️ **No behaviour change.** Output is byte-for-byte identical to v1.0.105 for every sample; all 141 regression tests pass unchanged. This bump marks a build, it does not carry a fix.
- 📄 Version strings aligned across `PubSubApp.csproj` and every `docs/` header stamp.

### v1.0.105 (08/18/26)
**Endless Aisle orders are always `REG:ORG`:**
- 🔧 **Price vehicle forced** - An Endless Aisle line now prints `SLFPVC=REG` / `SLFREF=ORG` regardless of what OREA sends. The Aug 11 sale capture carries `priceVehicle: "OVD:OVR"` with a price override, which previously produced `SLFPVC=OVD` / `SLFREF=OVR`.
- 🔧 **Dependent fields follow** - Everything keyed off the price vehicle now derives from the forced value rather than the payload: `SLFRSN` no longer picks up `POV0`+override reason (the sale printed `POV01406`; now blank), `SLFADP` zeroes under the existing "zeros when PVCode is REG" rule, and `SLFADC`/`SLFOVR` are pinned to `0000`/zeros since the line is a regular-price sale.
- ℹ️ **Refund `SLFRSN` is unaffected** - `RRT0`+reason still prints on an EA refund; the reason chain tests `transactionType == RETURN` before it reaches the price-vehicle branch, so only the sale's override reason was removed.
- ℹ️ Implemented as a single `effectivePriceVehicle` value that every dependent rule reads, rather than patching each field — reading the raw payload in those places is what let an `OVD:OVR` EA sale keep a reason the line no longer represents. Only the `ea_sale` baseline moved; no non-EA sample changed.

### v1.0.104 (08/12/26)
**Version marker — no mapping changes.**
- ℹ️ **No behaviour change.** Output is byte-for-byte identical to v1.0.103 for every sample; all 141 regression tests pass unchanged. This bump marks a build, it does not carry a fix.
- 📄 Version strings aligned across `PubSubApp.csproj` and every `docs/` header stamp.

### v1.0.103 (08/12/26)
**Endless Aisle in-store payment and refund (`SLFLNT = 42`):**
- ✨ **New `ENDLESS_AISLE` line type** - An in-store Endless Aisle payment or refund now presents as a single line `42` carrying the web order total, so MMS/SODA see an EA order rather than merchandise. Detected from `item.altIds` `type="sodaType"`, `value="ENDLESS_AISLE"` — a sibling of the existing `SODA`→`30` branch, mutually exclusive with it.
- ✨ **Field mapping** - `SLFSKU=000000000` (forced; the refund payload sends `999999999`), `SLFQTY=000000100`, `SLFTX1–4=N`, and `SLFORG`/`SLFSEL`/`SLFEXT` all carrying the absolute web order total from `extendedPrice`. `originalUnitPrice` is unusable here — the sale capture sends `0.00` in it while the real value sits in the other two fields.
- ✨ **`SLFRFD`** - 5-digit `storeId` + rightmost 10 digits of `sodaRef`, right-padded with one space to fill the 16-character field. The CR specified a 15-character value against a 16-character field; confirmed with Rona that the length column was the error, not the formula. Left as specified it would have failed `RecordSetValidator` and the subscriber would have ACKed and dropped the transaction.
- ℹ️ **The refund direction needed no new code** - `SLFTTP=11`, `SLFQTN`/`SLFEXN` `-`, `SLFRSN=RRT0`+reason, `TNFTTP=11` and `TNFAMN="-"` are all produced by the existing return mapping. Only `SLFLNT` and `SLFSKU` differed.
- ℹ️ **`lineBusiness.detailType` is deliberately ignored** - EA payloads also carry the line type there, but detection keys off `sodaType` to stay consistent with every other flow and avoid depending on a field introduced for Endless Aisle alone.
- ✨ Both real captures added as regression cases under `samples/Endless Aisle/`; all 33 pre-existing baselines unchanged.

### v1.0.102 (07/31/26)
**Clear `SLFSLN` and `SLFQTN` on return output:**
- 🔧 **Tax lines no longer sign `SLFQTN`** - Every `X*` tax line on a `RETURN` printed `SLFQTN="-"`. A tax line has no quantity to sign — `SLFQTY` is the constant `000000100` — so the direction belongs on `SLFEXN` alone. Now blank, which is what `SALE` and `ADJUSTMENT` tax lines already did; this brings `RETURN` into line with them rather than introducing a new rule.
- 🔧 **`SLFSLN` blank on return SKU lines** - The field is computed from the payload's `unitPrice` sign, and ORAE's conventions differ between captures: the no-receipt return sends a **negative** `unitPrice` where the with-receipt one sends positive. So the `-` leaked into `SLFSLN` on some returns and not others. Now pinned blank on every return line, matching the tax-line rule from v1.0.96.
- ℹ️ The eco-fee `83` line is deliberately **unchanged** — it carries a real SKU rather than `000000000`, so it follows the SKU-line rule and keeps `SLFQTN="-"`.
- ⚠️ Scope covers `transactionType = RETURN` and the return leg of an `ADJUSTMENT`. Five return baselines moved, by exactly these two fields and nothing else; no sale, adjustment or gift-card baseline shifted. **No fixture exists for a SODA return** — the fix is transaction-wide so it applies, but that shape has not been captured. *(Tax-exemption returns were captured later and are covered by `samples/Tax Exemptions/`.)*

### v1.0.101 (07/29/26)
**`SLFTX1-4` charged-tax flags on cross-region returns:**
- 🔧 **A tax that names its own jurisdiction now sets the flag from that jurisdiction, not the store's province** - Returning a Quebec purchase at an Ontario store (store 41100 → 55010, receipts 2136 → 4839) put the item's `FED`/`PQ` taxes through the *Ontario* rate split, producing `SLFTX1=N SLFTX2=N SLFTX4=Y` on the SKU line. It now produces `SLFTX1=Y SLFTX2=Y SLFTX3=N SLFTX4=N` — identical to the flags on the original QC sale, which is the point.
  - `TX1` = provincial sales tax (PST/QST) · `TX2` = federal GST · `TX3` = Ontario full HST (13%) · `TX4` = Ontario partial HST (5%) · Atlantic HST sets `TX1`+`TX2`.
  - This is the SKU-line half of the same defect v1.0.98 fixed for the aggregate **tax lines**; that change corrected `SLFACD`/`SLFTCD`/`SLFLNT` but left the per-item flags keyed to the store.
  - ⚠️ Scoped deliberately: only taxes carrying a **recognised** `jurisdiction.region` are routed this way. A region-less tax keeps the historical store-province heuristics, because the two old code paths disagreed on the ambiguous case — the aggregate line defaulted to `HON1`, the flag defaulted to full HST — and unifying them silently flipped `SLFTX3`→`SLFTX4` on three unrelated Ontario baselines.
- ✨ Both real captures added under `samples/Cross Region/` (QC sale 2136 and the ON return 4839); the `Returns/adjustment_cross_region` baseline is corrected by the same fix.
- ✅ The ticket asks for `SLFTX4 = <BLANK>`; the field emits `N`, matching every other transaction including the original QC sale. **Confirmed 07/31/26 that `N` is correct** — `<BLANK>` meant "not `Y`". No code change; the ticket is fully satisfied by this version.

### v1.0.100 (07/27/26)
**Price adjustment legs are paired on `parentLineId` instead of inferred:**

v1.0.97–98 identified the two halves of a price-adjustment pair by SKU (for the reason code) and by pricing sign (for return-vs-sale). The payload states the relationship outright — the sale leg's `parentLineId` is its return leg's `lineId` — and using it closes three defects at once. A link only counts as a pair when both ends carry the same SKU, which distinguishes it from `parentLineId`'s other meaning (an EPP coverage item pointing at the SKU it covers).

- 🔧 **Duplicate SKU no longer cross-contaminates reason codes** - One SKU adjusted twice in a transaction put the *first* pair's reason on all four lines, so a pair's two legs disagreed — the exact AC1/AC2 invariant the lookup existed to guarantee. Each leg now takes its own partner's reason.
- 🔧 **A `$0` adjustment leg is no longer mistaken for a sale** - All three sign discriminators (`extendedPrice`, `originalUnitPrice`, `quantity`) skip zero, so a leg repriced to or from `$0` fell through and **both** halves printed as sale lines (`SLFLNT 01`, blank `SLFQTN`/`SLFEXN`, `SLFADC ####`) — the refund side vanished from the ledger. Pairing is now explicit, so the sign test is only a fallback for an unpaired item.
- 🔧 **EPP-coverage adjustments emit lines in the right order** - `parentLineId` is overloaded, so an adjustment whose item is EPP coverage put the sale leg into the EPP child map and emitted `item, item, fee, fee` instead of the `item, fee, item, fee` every other adjustment produces. Adjustment sale legs are now excluded from that map. ℹ️ Both legs still print `SLFLNT 21` — consistent with how EPP lines behave on returns, where the sign fields do the differentiating.
- 🔧 **An eco fee keeps its own `code`** - The cross-leg borrow overwrote both `authority` *and* `code` whenever `authority` was missing, discarding a code the fee itself stated. Only missing values are filled now; the Jul 21 QC capture (return leg omits both) is unchanged.
- 🧹 Removed dead `lineIdToIndex`, `HasStandardGiftCardActivation`, `HasRegularItems`.
- ✨ Four regression cases under `samples/Adjustment Pairing/` (synthetic — none of these shapes appears in a real capture yet); all four fail against the pre-fix mapper. All 39 pre-existing baselines byte-for-byte unchanged.

### v1.0.99 (07/27/26)
**Fixed-width overflow guards on two payload-driven fields:**
- 🔧 **`SLFRSN` is now truncated, not just padded** - `RRT0`/`POV0`/`IDS0` append a reason string taken straight from the payload, but the field is a fixed 16 and the code only called `PadRight(16)`. A `return.reason` longer than 12 characters produced an over-long field, which fails `RecordSetValidator` — and the production subscriber **ACKs and drops** a failing message, so the entire transaction would be silently lost rather than retried. Reproduced with an 18-character reason (`SLFRSN length is 22, but maximum is 16`); now truncates to 16 and publishes.
- 🔧 **`TNFAUT` overflow on large gift card activations** - The activation value in cents is zero-padded to 6 digits, so an activation of **$10,000.00 or more** produced 7 digits and dropped the transaction the same way. The value is now clamped to `999999` with an **Error**-level log naming the true amount. ⚠️ The clamped value is deliberately wrong — `TNFRDS` on the same line still carries the true amount (e.g. `00000012500.00 A`), so nothing is lost, but **how a ≥$9,999.99 activation should be represented in `TNFAUT` needs a decision from Rona.**
- ✨ Both guards locked in as regression cases under `samples/Field Limits/` (synthetic — no real capture has exercised either limit).

### v1.0.98 (07/23/26)
**Price adjustments validated against real captures; cross-region tax fix:**
- 🔧 **Adjustment leg detection corrected** - Real Jul 21 captures disproved two v1.0.97 assumptions: BOTH legs carry a `return` node, and the return leg's quantity is **positive**. The legs are distinguished by pricing sign (return leg has negative `extendedPrice`/`originalUnitPrice`). With the v1.0.97 heuristic every adjustment line would have printed as a return line.
- 🔧 **`SLFEXN` forced `-` on return lines** - The computed extended value (qty × unit price) can come out positive on a return line (adjustment legs have positive quantity; ORAE sign conventions also vary — the no-receipt return capture carries a negative `unitPrice` where the with-receipt one is positive). The sign is now pinned per the mapping doc rather than inherited from arithmetic. **This also corrects the `return_no_receipt` baseline, which had frozen a blank `SLFEXN` in v1.0.96.**
- 🔧 **Cross-region taxes print under their own jurisdiction (`SLFACD`/`SLFTCD` bug, long open)** - Tax records were bucketed by the *store's* province, so an ON-store adjustment refunding a QC purchase lumped the return's `FED`/`PQ` taxes into a single mislabelled `XI`/`HON1`/`GST` line. Every item tax is now bucketed by its **own** `jurisdiction.region` (`HON`→`XH`, `HON1`→`XI`, `FED`→`XG`, `PQ`→`XQ`, `BC`/`MB`/`SK`→`XR`/`XM`/`XS`, Atlantic HSTs likewise); region-less taxes keep the store province's historical heuristics. The five near-identical per-province tax blocks consolidated into one bucketing loop + emitter (~430 lines removed); all pre-existing same-region baselines byte-for-byte unchanged.
- 🔧 **Eco-fee pair borrows `authority`/`code` across legs (AC3)** - The QC capture's return-leg fee omits `authority`/`code` that the sale leg carries; the fallback printed mismatched `SLFACD` (`FED` vs `22`). Both `83` lines now print identically apart from sign fields.
- ✨ **Fixtures are now the three real Jul 21 captures** (`adjustment_two_skus`, `adjustment_cross_region`, `adjustment_qc_ecofee`), replacing the v1.0.97 synthetics which encoded the wrong payload shape.

### v1.0.97 (07/23/26)
**Price adjustment transactions (`transactionType = "ADJUSTMENT"`):**
- ✨ **Two RIMSLF line pairs per adjusted SKU** - The return leg prints per the returns mapping (`SLFTTP=11`, `SLFLNT=11`, `SLFQTN`/`SLFEXN` `-`, positive amounts, ADC/ADP/OVR pinned to zeros); the re-sale leg prints per the sales mapping at the adjusted price with **`SLFTTP` staying `11`** and `SLFLNT=01`. Previously `ADJUSTMENT` fell through to the default and mapped as a plain `01` sale.
- ✨ **`SLFRSN` = `POV0` + `items[n].return.reason` on both legs** - The sale leg copies the reason from its SKU-paired return leg when it carries no `return` node itself.
- ✨ **Tax lines** - Same jurisdiction on both legs → one combined line with the net amount, `SLFEXN` `-` when the returned tax exceeds the re-sold tax. Different jurisdictions → separate lines (return jurisdiction with `-`, sale jurisdiction positive). Falls out of the existing per-jurisdiction aggregation plus the v1.0.96 sign handling — verified, not assumed.
- ✨ **Eco fees** - An adjusted SKU with an eco fee prints two identical `11`/`83` lines, distinguished only by the sign fields.
- ⚠️ **Built without a real ORAE capture — every fixture is synthetic** (derived from the Jul 21 return capture). Documented assumptions, each of which a real capture should confirm:
  1. ORAE sends **two items per adjusted SKU**: a return-shaped leg (negative quantity, `return.reason`, original price) and a sale-shaped leg (positive quantity, adjusted price).
  2. The return leg is recognised by its `return` node or negative quantity.
  3. The sale leg may omit `return.reason`; it is copied from the SKU-paired return leg.
  4. `references.originalEvent` semantics are identical to returns; tax-line `SLFQTN` stays blank (sign rides on `SLFEXN`).

### v1.0.96 (07/22/26)
**Return transactions (with & without receipt) per the returns mapping document:**
- ✨ **New models** - `transaction.subType` (`RETURN_WITH_RECEIPT` / `RETURN_NO_RECEIPT`), `items[n].return` (`originalLineId`, `reason`), and `references.originalEvent` (`businessDay`, `registerId`, `sequenceNumber`, `storeId`).
- 🔧 **`SLFRSN`** - Now `RRT0` + `items[n].return.reason` (e.g. `RRT00204`), same shape as the existing `POV0`+reason convention. Previously the reason was never appended.
- 🔧 **`SLFOST` / `SLFOTS` / `SLFOTD` / `SLFOTR` / `SLFOTT`** - Now sourced from `references.originalEvent` (the original sale) on `RETURN_WITH_RECEIPT`; all zeros on `RETURN_NO_RECEIPT`. Previously they echoed the *current* event's store/date/register. Tax lines always carry zeros, matching the sales flow.
- 🔧 **`SLFADC`** - Was `####` on every return: the ad-price check compared positive `unitPrice` against negative `originalUnitPrice`. Returns now always print `0000` (and `SLFADP`/`SLFOVR` stay 9 zeros with blank signs) per the mapping document.
- 🔧 **`SLFORN` / `SLFOPN`** - Blank on returns; `SLFORG`/`SLFORT` stay positive. The return is signalled by `SLFQTN`/`SLFEXN`, not by price signs.
- 🔧 **Tax lines (`XH`/`XI`...)** - Return tax amounts printed as embedded negatives (`0000-1297`). `SLFSEL`/`SLFEXT` are now positive absolute values with the sign on `SLFEXN`; `SLFSLN` is always blank.
- 🔧 **`SLFTX1-4`** - Were stuck at `N` on returns: charged-tax detection skipped any tax with amount `<= 0`, and return taxes are negative. Now only zero (not-charged) taxes are skipped, so the flags match the original sale's.
- 🔧 **Eco fees on returns** - A negative fee amount was skipped entirely, so the `83` line never printed; the range-counting used by record reordering had the same predicate, which could silently drop an unrelated SKU line once emission was fixed. Both now accept non-zero amounts: a returned SKU with an eco fee prints `11`/`11` followed by `11`/`83`, positive amounts, sign on `SLFEXN`.
- ℹ️ `TNFTTP=11` and `TNFAMN="-"` on tenders already worked and are unchanged; the acceptance criteria's `TNFLNT` does not exist in the tender layout — `TNFTTP` carries the `11`. The cross-region `SLFACD`/`SLFTCD` bug noted in the mapping doc is not reproducible with same-region captures and remains open.
- ✨ Regression cases: both real Jul 21 captures (`samples/Returns/return_with_receipt.json`, `return_no_receipt.json`) plus a synthetic eco-fee return derived from the with-receipt capture.

### v1.0.95 (07/15/26)
**One PC tender line per Gift Card activation:**
- 🔧 **`PC` line is now emitted per activation, not per transaction** - A cart activating more than one gift card produced a single `PC` line describing only the **first** card; every subsequent activation was dropped. The order side was already correct (each activation got its own `SLFLNT=45` line), so a 2-card cart emitted two `45` lines but one `PC`. The tender block asked `HasGiftCardActivation()` ("is there *any* activation?") and then read `GetFirstGiftCardToken()` / `GetFirstGiftCardOriginalUnitPrice()`. It now iterates every activation item in item order.
  - Each `PC` carries its own `TNFCCD` (card token), `TNFAUT` and `TNFRDS` (that card's `originalUnitPrice`), with `TNFAMT` zero and `TNFMSR="S"` as before.
  - Covers all three combinations: multiple regular, multiple promo, and mixed regular + promo. `IsGiftCardActivation` already matched both forms (a `giftCard` node, or an attribute-only promo), so no detection change was needed.
  - Promo activations carry no `giftCard` node, so their `PC` line's `TNFCCD` stays blank — unchanged behaviour, now applied per card.
- ℹ️ **`PP` is unchanged, and this is confirmed correct** — one `PP` line per transaction carrying the summed promo value across all promo activations, alongside one `PC` per card. Two promo activations of `$100.00` + `$50.00` produce a single `PP` of `$150.00` and two `PC` lines of `$100.00` and `$50.00`. Only `PC` was ever per-card.
- ✨ Added `GC Activation/two_regular_activations.json` (real capture, 2 regular cards) plus synthetic multi-promo and mixed fixtures as regression cases. No existing baseline changed: every prior sample activates exactly one card.

### v1.0.94 (07/14/26)
**Transaction times no longer depend on the host timezone:**
- 🔧 **`occurredAt` is now bound as `DateTimeOffset`** - It was a `DateTime`. System.Text.Json binds `"...Z"` to `Kind=Utc` and leaves the value alone, but binds an explicit numeric offset (`"...-04:00"`) to `Kind=Local`, **silently converting it to the host machine's timezone**. `ApplyTimezoneAdjustment` documents and relies on `occurredAt` being UTC, so for offset-bearing payloads it subtracted the store offset a second time.
  - Affected only payloads whose `occurredAt` carries a numeric offset rather than `Z`. Among the samples that is `transactionBurned.json` alone — burn events are emitted with a local offset.
  - The times were wrong on **every** host, not merely inconsistent between them: an Eastern host produced `032745` and a UTC host `072745` for the same event, where `072745` is correct per the store-region rule below.
  - `Z`-suffixed payloads are unaffected; every other sample baseline is byte-for-byte unchanged.
- 🔧 **`transactionBurned` baseline corrected** - `TNFTTM` / `TNFCTM` `032745` → `072745`.
- ℹ️ Stores with no `timeZone` in the payload still use the fixed `-5` / `-8` region heuristic, which ignores DST by design. DST-correct handling requires the store to send an IANA `timeZone`.

### v1.0.93 (07/14/26)
**Config no longer depends on the working directory:**
- 🔧 **`appsettings.json` resolves from the binary's directory** - Config was loaded with `SetBasePath(Directory.GetCurrentDirectory())`, so launching `PubSubApp.exe` from anywhere other than its own output folder died with an unhandled `FileNotFoundException` before any logging was initialised. Now `SetBasePath(AppContext.BaseDirectory)`, where the build already copies the file. The documented `cd PubSubApp; dotnet run --test ...` workflow is unchanged; the app can now also be invoked by absolute path from any directory.
- 🔧 **Missing config reports cleanly** - A missing `appsettings.json` now prints an error and exits `2` (bad invocation) instead of throwing an unhandled exception.

### v1.0.92 (07/14/26)
**Test-mode output files no longer overwrite each other:**
- 🔧 **`--test` input/output filenames now use millisecond precision** - `Input_{timestamp}_test.json` and `RecordSet_{timestamp}_test.json` used whole-second timestamps (`yyyyMMddHHmmss`), so processing several files within the same second silently overwrote all but the last. A run takes roughly 180ms, so four consecutive `--test` invocations collapsed into a single output file. Now `yyyyMMddHHmmssfff`.
- ℹ️ The subscriber paths were unaffected: they already disambiguate with `message.MessageId`.

### v1.0.91 (07/14/26)
**Meaningful process exit codes:**
- 🔧 **Failures are no longer reported as success** - `Main` returned `void`-equivalent `Task`, so every failure path fell through to exit code `0`. A rejected payload, a missing input file, and a clean run were indistinguishable to any script or scheduler invoking the app. `Main` now returns `Task<int>`:
  - `0` success
  - `1` payload rejected by ORAE or RecordSet validation
  - `2` bad invocation — config error, missing `--test` path, or input file not found
  - `3` unexpected error
- 🔧 **`--test` no longer swallows crashes** - The catch-all around the test-mode pipeline logged the exception and then returned normally, exiting `0`. It now returns `3`.
- 🔧 **Fatal PubSub auth failure exits non-zero** - After exhausting authentication retries the daemon returned without a code, which a service supervisor read as a clean shutdown. It now returns `3`.

### v1.0.90 (07/14/26)
**Ontario First Nation partial tax exemption (3rd tax scenario):**
- ✨ **Scenario 3 — manual First Nation partial exemption** - A fully-taxable Ontario SKU manually exempted at the register now maps to `SLFTX3="O"` / `SLFTX4="Y"`. Detected per-SKU via a `items.taxes[]` entry with `status="A"` (the zeroed HON/13% line), gated on `transaction.qualifiers.isTaxExemptTransaction`. The remaining federal 5% (HON1) continues to drive `SLFTX4="Y"`.
  - Scenario 1 (no tax, e.g. water) → `N N N N` and Scenario 2 (federal only, e.g. mask) → `N N N Y` are unchanged; all three can co-exist per-SKU on one transaction
- ✨ **SLFTE1/SLFTE2/SLFTEN** - Populated on every merchandise SKU line when `transaction.qualifiers.isTaxExemptTransaction=true` (previously always blank):
  - `SLFTE1` ← `transaction.taxExemption.certificateId`
  - `SLFTE2` ← `extensions.x-tax-exemption-band`
  - `SLFTEN` ← `extensions.x-tax-exemption-customerName`
- ✨ **New models** - `Qualifiers` / `TaxExemption` on `Transaction`, `status` on `TaxDetail`, and a root-level `extensions` dictionary on `RetailEvent`
- 🔧 **ORAE validation fix** - The "SKU cannot be charged both full HST (13%) and Partial HST (5%)" rule now skips `status="A"` (exempted, zeroed) tax lines, which previously rejected valid First Nation exemption transactions

### v1.0.89 (07/07/26)
**SODA detection moved to item-level (mixed-cart support):**
- ✨ **Per-item SODA detection** - SODA overrides now driven by `item.altIds[]` (entries with `type=sodaType` / `value=SODA` and `type=sodaRef`) instead of `order.externalIds[]`. Mixed carts with both SODA and regular items now map correctly — only SODA items receive LineType=30 overrides, while regular items keep their normal mapping.
- ✨ **`AltId` model** - New `AltId` class and `Item.AltIds` property added to support per-item detection.
- 🔧 **Removed transaction-level SODA detection** - `IsSodaOrder`, `GetSodaReferenceId`, `IsSodaDeposit` (all `RetailEvent`-scoped) replaced by `IsItemSoda`, `GetItemSodaRefId`, `IsItemSodaDeposit` (all `TransactionItem`-scoped).

### v1.0.88 (07/06/26)
**PP tender TNFMSR fix:**
- 🔧 **`TNFMSR` (PP line) → `"S"`** - The promo gift card (`PP`) tender line now emits `TNFMSR = "S"`, matching the `PC` line. Previously it inherited the default blank space from the base tender record.

### v1.0.87 (07/06/26)
**Fix SLFLNT for merchandise in mixed GC activation transactions:**
- 🔧 **`SLFLNT` (non-GC items)** - In transactions containing both a gift card activation and regular merchandise, non-GC items incorrectly received `SLFLNT = "45"` (gift card line type) instead of `"01"` (regular sale). Caused by `HasGiftCardTender()` detecting item-level `giftCard` objects, which set the transaction-wide line type to `"45"`. Reverted to only check tenders for `method == "GIFT_CARD"`; per-item GC activation is already handled by `IsGiftCardActivation()`.

### v1.0.86 (07/02/26)
**Gift Card Activation PP/PC tender flag fixes:**
- 🔧 **`TNFMSR` (PC line) → constant `"S"`** - The activation PC tender line now always emits `S` in the mag-stripe flag for every GC activation, instead of echoing the `x-giftcard-activation` attribute value (which produced `A` for promo GCs and blank for standard GCs whose item has only a `giftCard` node).
- 🔧 **`TNFRDS` (PC line) trailing marker → constant `"A"`** - The reference-description activation marker is now always `A` (e.g. `00000000100.00 A`), regardless of whether the item carries an `x-giftcard-activation` attribute. Previously standard GC activations left it blank.
- 🔧 **`TNFCCD` (PP line) → blank** - The promo (`PP`) tender line no longer copies the gift card token into the card-number field; it stays blank. The `PC` line still carries the token.
- 🧹 Removed the now-unused `GetPromoGiftCardToken` and `GetFirstGiftCardActivationFlag` helpers. Added a `Standard GC Activation` regression baseline; refreshed the promo baselines.

### v1.0.85 (06/30/26)
**Attribute-only Gift Card activation detection:**
- 🔧 **`IsGiftCardActivation`** - Now also recognizes activations signaled solely by the `transaction.items[n].attributes["x-giftcard-activation"]` flag (non-empty, non-`0`), in addition to the existing `giftCard` node. Some ORAE payloads — notably 100% Promo Gift Cards — carry no `giftCard` object at all, so these transactions previously fell through to the default line type instead of `45` and emitted no PP/PC tender lines.
- 🔧 **`SLFLNT = 45` + PP/PC lines restored** - All GC-activation helpers (`HasGiftCardActivation`, `HasPromoGiftCardActivation`, `HasStandardGiftCardActivation`, `HasRegularItems`, `GetPromoGiftCardTotal`, token/price/flag lookups) now route through `IsGiftCardActivation`, so attribute-only activations correctly produce the `45` order line and the PP (promo value from the `PromoGiftCard` discount `appliedAmount`) and PC tender lines. Payloads that include a `giftCard` node are unchanged.

### v1.0.84 (06/23/26)
**SODA Order SLF fix:**
- 🔧 **`SLFRSN`** - Always blank (16 spaces) on SODA orders. Previously a SODA order that was also a price override (`priceVehicle = OVD:OVR`) leaked a `POV0…` reason code into `SLFRSN`; the SODA override block now clears it alongside the other SODA field overrides.

### v1.0.83 (06/23/26)
**Promo Gift Card Activation mapping fixes:**
- 🔧 **`SLFSEL` / `SLFEXT`** - Gift card activation item lines now use `items.pricing.originalUnitPrice` (the value loaded onto the card) instead of `unitPrice`. For a Promo GC the customer pays `$0` (`unitPrice=0`) while the card is loaded with `originalUnitPrice`; standard GCs are unaffected since the two are equal.
- 🔧 **`TNFAUT` / `TNFRDS` (PC tender line)** - Now derived from `originalUnitPrice` instead of `unitPrice`, so the activation auth amount and reference description carry the correct loaded value.
- 🔧 **`TNFMSR` and `TNFRDS` activation flag** - Both now populated from `transaction.items[n].attributes["x-giftcard-activation"]` (e.g. `A`). Left blank when the attribute is absent.

### v1.0.82 (06/18/26)
**SODA Order SLF Mapping (Deposit + Tender):**
- ✨ **SODA detection** - A transaction is a SODA order when `order.externalIds[]` contains `system=TACTILL` with `id=SODA_ORDER`. Subtype derives from the last 2 chars of the `system=ReferenceDescription` id: `00` → Deposit, `>00` → Tender
- ✨ **SODA SLF field overrides** - Applied to every item line on a SODA order (tax lines still emit; tender file unaffected):
  - `SLFLNT` → `30`
  - `SLFSKU` → `000000000` (9 zeros)
  - `SLFADP` / `SLFOVR` / `SLFORT` → `000000000` (9 zeros)
  - `SLFUPC` → `0000000000000` (13 zeros)
  - `SLFTX1`–`SLFTX4` → `N`
  - `SLFRFD` → raw `ReferenceDescription` id, right-padded to 16
  - `SLFZIP` → 10 blanks, `SLFSCN` → blank
  - `SLFPVC` → `REG `, `SLFREF` → `ORG         `
  - **Deposit:** `SLFORG` → `000000000`
  - **Tender:** `SLFORG` → `pad9(item.pricing.unitPrice)`, zeros if `$0`
  - `SLFSEL` → `pad9(item.pricing.unitPrice)`, `SLFEXT` → `pad11(item.pricing.unitPrice)`, zeros if `$0`

### v1.0.80 (06/15/26)
**Payment On Account (POA) SLF Mapping:**
- ✨ **POA detection** - A transaction is POA when `order.externalIds[]` contains `system=TACTILL` with `id=PAYMENT_ON_ACCOUNT_ORDER`
- ✨ **POA SLF field overrides** - When POA, only these SLF fields are modified (all others keep normal mapping; tender file unaffected):
  - `SLFLNT` → `43` (AR payment)
  - `SLFSKU` → `000000000` (9 zeros, no SKU for POA)
  - `SLFADP` → `000000000` (9 zeros, no ad price)
  - `SLFORG` / `SLFOVR` → payment amount from `items.pricing.extendedPrice`
  - `SLFORT` → follows `SLFORG` (spec: `=SLFORG`)
- ✨ **New model** - `Order` / `ExternalId` classes added to `RetailEvent`

### v1.0.78 (06/09/26)
**StreamingPull Watchdog Deadlock Fix & ProcessFiles Build Restore:**
- 🔧 **Bounded `StopAsync`** - The idle watchdog correctly detected a stalled StreamingPull but then deadlocked inside `SubscriberClient.StopAsync` when the dead gRPC stream couldn't drain pending ack/modify-ack ops, producing multi-day silence that only a process restart cleared. `StopAsync` is now bounded to 30s in both the watchdog helper and the `finally` cleanup; if it doesn't unwind, the orphaned task is abandoned (and observed to avoid `UnobservedTaskException`) so the reconnect loop can build a fresh `SubscriberClient` with a new channel
- 🔧 **IdleTimeoutMinutes 10 → 30** - Raised in `appsettings.json` to reduce false positives during legitimately quiet periods
- 🔧 **ProcessFiles entry point** - Added a static `Main` delegating to `MainClass.Main1` so the project has an entry point (fixes CS5001)
- 🔧 **Nullable DTO properties** - Marked JSON DTO reference properties on `RetailEvent` / `BusinessContext` / `Transaction` / `TransactionItem` / `Pricing` as nullable to match the mapper's null-conditional access; clears 13 CS8618 warnings without forcing required-field semantics on the deserializer

### v1.0.77 (06/02/26)
**Gift Card Activation Tender Fixes (PP/PC):**
- 🔧 **PP amount (TNFAMT)** - Now the promotional value being booked, sourced from the `PromoGiftCard` discount `appliedAmount`, instead of the gift card's resulting balance (`giftCard.amount.value`)
  - Example promo GC activation: PP changes from `$725.00` (balance) to `$75.00` (promo value)
- 🔧 **PC amount (TNFAMT)** - Per-item activation total: promo GCs contribute the promotional value (same source as PP); standard GCs still contribute the loaded card value (`giftCard.amount.value`)
  - Example promo GC activation: PC changes from `$725.00` to `$75.00`; standard-GC activations unchanged
- ✨ **TNFCCD (CreditCardNumber)** - PP and PC lines now populated from `giftCard.cardToken` (e.g. `600649*********7617`) instead of blank
- ✨ **GetItemPromoDiscountAmount** - Shared helper for the `PromoGiftCard` discount lookup used by both PP and PC

### v1.0.36 (02/02/26)
**SLFTTP/SLFLNT Mapping Corrections & New Model Enhancements:**
- ✨ **SLFTTP Corrected** - Proper transaction type codes:
  - RETURN → "11" (was "02"), VOID → "87" (was "11"), POST_VOID → "88", AR_PAYMENT → "43"
  - Employee SALE → "04" (restored from temporary "01")
- ✨ **SLFLNT Corrected** - Line type mappings updated:
  - Employee → "04", VOID → "87", POST_VOID → "01"
  - Gift card tender → "45", Customer → "02"/"12"
- ✨ **MapTaxAuthToLineType** - Tax line types from TBLFLD TAXTXC mapping table
  - BC→XR, FED→XG, HNB→XN, HNF→XF, HNS→XV, HON→XH, HON1→XI, HPE→XP, MB→XM, PQ→XQ, SK→XS
- ✨ **SLFNUM (Customer Number)** - 10-digit padded from `actor.customer.customerIdToken`
- ✨ **SLFACD** - Blank for order records; `taxes.jurisdiction.region` for tax records
- ✨ **SLFTCD** - Blank for order records; `taxes.taxCode` (first with jurisdiction) for tax records
- ✨ **SLFRSN (Reason Code)** - Default 16 blank spaces; RRT0 (return), VOD0 (void), POV0 (override), IDS0 (manual discount)
- ✨ **SLFSCN (Item Scanned)** - Y if item.gtin > 0, N otherwise; blank for tax records
- ✨ **SLFUPC** - Populated from `item.gtin`:
  - If GTIN > 13 digits: take rightmost 13 characters (chop left)
  - If GTIN ≤ 13 digits: pad left with zeros to 13 characters
  - If no GTIN: "0000000000000" (13 zeros)
- ✨ **TNFRDS** - Always blank for all tender types

**New Model Classes:**
- ✨ **Customer** - `customerIdToken` property for customer number
- ✨ **TaxJurisdiction** - `country`, `region`, `locality`, `authorityId`, `authorityName`
- ✨ **Item.Gtin** - UPC code from ORAE item data
- ✨ **TransactionItem.Attributes** - Dictionary for EPP detection via `x-epp-coverage-identifier`

**Validation & Error Handling:**
- ✨ **ValidateOraeCompliance** - Updated for ORAE 2.0.0 schema with Money validation, ISO-4217 currency check
- ✨ **ACK on validation failure** - Invalid messages now ACKed to prevent redelivery loops
- ✨ **Original tx fields** - Updated references to use corrected SLFTTP codes (01/04/43 → zeros, 11/87/88 → populated)

### v1.3.0 (01/26/26)
**Ontario Tax Consolidation & Actor Structure:**
- ✨ **Ontario Tax Consolidation** - All item taxes combined into ONE tax record per transaction
  - Province detection via `GetProvince()` method
  - Transaction-level tax total calculation across all SKUs
  - `TaxAuthCode`: "HON" (Full HST 13%) or "HON1" (Partial HST/GST 5%)
  - `ExtendedValue` and `ItemSellPrice` contain combined tax amount
  - Non-Ontario provinces maintain per-item tax records
- ✨ **Actor/Cashier Structure** - Moved to root level of RetailEvent
  - `actor.cashier.loginId` parsed from root instead of transaction
  - Supports ACO (Assisted Checkout) salesperson logic
- ✨ **SLFSPS (SalesPerson) Logic** - SCO vs ACO determination
  - **SCO** (Self-Checkout): Register starts with "8" → uses `Workstation.RegisterID` padded to 5 digits
  - **ACO** (Assisted Checkout): Register doesn't start with "8" → uses `actor.cashier.loginId` padded to 5 digits
  - ⚠️ **Superseded in v1.0.111.** The register is never used, and a long `loginId` is truncated from the right. See that entry.
- ✨ **SLFTCD (TaxRateCode)** - Blank for order records; maps from `taxes.taxCode` (first with jurisdiction) for tax records
- ✨ **All Date/Time Fields** - Timezone adjustment applied consistently
  - `SLFTDT`, `SLFTTM`, `TNFTDT`, `TNFTTM` all use `ApplyTimezoneAdjustment()`
  - Western region (BC, AB, SK, MB): -8 hours
  - Eastern region (ON, QC): -5 hours

**Tender Field Enhancements:**
- ✨ **TNFRDC (ReferenceCode)** - Always blank ("") for all tender types
- ✨ **TNFRDS (ReferenceDesc)** - Always blank for all tender types
- ✨ **TNFCCD (CreditCardNumber)** - Last4 only, padded LEFT with asterisks
  - Format: `************1234` (19 chars total)
  - Security-enhanced format for PCI compliance
- ✨ **TNFMSR (MagStripeFlag)** - Added from `card.emv.tags.magStrip`
  - JSON path: `Transaction.Tenders[n].card.emv.tags.magStrip`
  - Padded/truncated to 1 character
  - Default: " " (1 space) when no card data

**Bug Fixes:**
- 🔧 **Pub/Sub Subscriber Async Fix** - Messages now received immediately
  - Changed from awaiting `StartAsync` directly to storing Task
  - Added 1-second initialization delay
  - Resolves issue where messages weren't processed until Ctrl+C pressed
- 🔧 **MapRetailEventToRecordSet** - Fixed missing closing braces
  - Added missing brace in non-Ontario tax processing section
  - Resolves "not all code paths return a value" compilation error
- 🔧 **Indentation Error** - Fixed closing brace alignment on line 2004

**Technical Improvements:**
- Added `Actor` and `Cashier` classes to data model
- Added `Emv` and `EmvTags` classes for EMV data
- Enhanced `DetermineTaxAuthority()` for Ontario-specific logic
- Province-based branching for tax record generation
- Improved code structure and error handling

### v1.2.0 (01/19/26)
**Field Formatting & Validation Improvements:**
- ✨ **SLFRFD (ReferenceDesc)** - Right justified with zeros to 16 characters using transaction number
- ✨ **SLFUPC (UPCCode)** - Set to "0000000000000" (13 zeros) when blank
- ✨ **SLFSPS (SalesPerson)** - Set to "00000" (5 zeros) when blank
- ✨ **SLFQTN (QuantityNegativeSign)** - "-" for RETURN transactions, "" for all others (based on transaction type, not quantity sign)
- ✨ **SLFORG (OriginalPrice)** - Set to "000000000" for tax records
- ✨ **SLFORT (OriginalRetail)** - Uses OriginalUnitPrice for order records, "000000000" for tax records
- ✨ **SLFRFC (ReferenceCode)** - Always empty string "" for all records
- ✨ **SLFTE1, SLFTE2, SLFTEN** - Always empty string "" for all records (tax exemption fields)
- ✨ **SLFADC (AdCode)** - Conditional logic based on pricing:
  - "####" when POS price ≠ regular retail (unitPrice ≠ originalUnitPrice)
  - "0000" when at regular price (unitPrice = originalUnitPrice)
  - Always "0000" for tax records
- ✨ **SLFEXT (ExtendedValue)** - Calculated value instead of using extendedPrice directly:
  - Formula: Quantity × Override (if pricing.override exists)
  - Fallback: Quantity × UnitPrice (if no override)
  - Formatted as 11-digit field with sign
- 🔧 **Negative sign fields** - All changed from " " (space) to "" (empty string) for non-negative values
  - Affects: SLFQTN, SLFORN, SLFADN, SLFOVN, SLFDSN, SLFSLN, SLFEXN, SLFOPN, TNFAMN

**Transaction Type-Based Field Logic:**
- ✨ **SLFOTS (OriginalTxStore)**
  - SALE (01): "00000" (5 zeros)
  - VOID (11) / RETURN (04): StoreId (padded to 5 chars)
- ✨ **SLFOTD (OriginalTxDate)**
  - SALE (01): "000000" (6 zeros)
  - VOID (11) / RETURN (04): Occurred date in YYMMDD format
- ✨ **SLFOTR (OriginalTxRegister)**
  - SALE (01): "000" (3 zeros)
  - VOID (11) / RETURN (04): Register number (padded to 3 chars)
- ✨ **SLFOTT (OriginalTxNumber)**
  - SALE (01): "00000" (5 zeros)
  - VOID (11): Transaction number from sequenceNumber (zero-padded to 5 chars)
  - RETURN (04): Source transaction ID (padded to 5 chars)

**Timezone & Date/Time Adjustments:**
- ✨ **SLFPDT (PollDate)** - Changed from DateTime.Now to transaction occurred date
- ✨ **Timezone adjustments** - Applied to SLFCTM, SLFCDT, SLFTTM, SLFTDT
  - Western region stores (BC, AB, SK, MB): Subtract 8 hours from occurredAt
  - Eastern region stores (ON, QC): Subtract 5 hours from occurredAt
  - Store region detection based on store ID patterns
  - Covers 200+ stores across all provinces

**ORAE Data Structure Enhancements:**
- ✨ **pricing.override field** - Added optional `override` field to Pricing class (CurrencyAmount type)
  - Allows incoming ORAE data to specify price overrides
  - Used in SLFEXT calculation when present
  - JSON property name: "override"

**Error Handling & Reliability:**
- ✨ **Invalid JSON handling** - Messages with invalid JSON are now ACKed instead of NACKed
  - Prevents infinite redelivery of malformed messages
  - Logs error details for debugging
  - Returns `SubscriberClient.Reply.Ack` for `JsonException`
  - Other exceptions continue to NACK for proper retry handling

**Technical Improvements:**
- Added `ApplyTimezoneAdjustment()` method for timezone conversion
- Added `IsWesternRegionStore()` helper to identify store regions by ID
- Changed from `PadOrTruncate()` to `PadNumeric()` for numeric fields requiring zero-padding
- Enhanced field initialization logic for tax line items
- Added try-catch for `JsonException` in message processing pipeline

### v1.1.0 (01/14/26)
**Major Features:**
- ✨ **Item-level tax parsing** - Comprehensive TaxDetail class with rate, amount, authority, and exemption tracking
- ✨ **Province-aware tax logic** - Ontario-specific rules (SLFTX2=N, SLFTX3=Y) with automatic province detection
- ✨ **Tax line items** - Separate LineType='XH' records for taxes with HON/HON1 authority codes
- ✨ **EPP (Extended Protection Plan) tracking** - Automatic detection and SLFZIP eligibility digit (0-9)
- ✨ **Enhanced field validation** - Reflection-based StringLength validation with detailed error messages
- 🔧 **Tax authority determination** - Intelligent mapping based on rates (13% HST → HON, 5% GST → HON1)
- 🔧 **Subtotal calculation** - Proper calculation from Net/Gross fields for tax rate determination
- 📝 **SLFRFD fix** - Always blank for item records per specification
- 📝 **Comprehensive documentation** - Validation tables HTML document for reference

**Technical Improvements:**
- Added System.Linq for LINQ operations
- Added System.Reflection for property introspection
- GetProvince() method for jurisdiction detection
- IsEPPItem(), IsSKUEligibleForEPP(), DetermineEPPEligibility() helper methods
- DetermineTaxAuthority() for HON/HON1 mapping
- ValidateStringFieldLengths() for comprehensive field validation

### v1.0.1 (12/03/25)
- Initial release with basic transformation logic
- ORAE v2.0.0 compliance validation
- OrderRecord and TenderRecord mapping
- Transaction type and line type mapping
- Fund code mapping for tenders

## Testing

### Test Mode
Run the application in test mode to process a single JSON file:

```bash
cd PubSubApp
dotnet run --test path/to/test-file.json
```

This will:
1. Read the JSON file
2. Validate ORAE v2.0.0 compliance
3. Transform to RecordSet
4. Validate output
5. Save output to file
6. Display validation results

### Sample Output Validation
The validation output includes:
- ✓ ORAE v2.0.0 compliance check
- ✓ RecordSet output validation
- ✓ Field length validation for all string fields
- ✓ Required field checks
- ✓ Tax logic validation (SLFTX flags, tax authority codes)
- ✓ EPP eligibility tracking validation

## Contributing

When contributing to this project:
1. Follow existing code style and patterns
2. Update validation documentation for schema changes
3. Add tests for new features
4. Update README.md with feature descriptions
5. Ensure all validation passes before committing

## License

Copyright © 2025-2026. All rights reserved.
