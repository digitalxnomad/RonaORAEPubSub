# Transaction Type Mapping Analysis

**PubSubApp v1.0.111 | RonaORAEPubSub | September 2026**

---

> Behaviour documented here that is still awaiting a specification decision from Rona is tracked
> in [Open_Questions.md](Open_Questions.md).

## Overview

The incoming `transaction.transactionType` drives two key output fields (**SLFTTP** and **SLFLNT**) plus several conditional behaviors across order, tax, and tender records.

### Valid Incoming Transaction Types

| transactionType | Description |
|-----------------|-------------|
| SALE | Regular purchase transaction |
| RETURN | Return of merchandise |
| EXCHANGE | Exchange transaction |
| VOID | Current transaction void |
| CANCEL | Cancel transaction |
| ADJUSTMENT | Adjustment transaction |
| NONMERCH | Non-merchandise transaction |
| SERVICE | Service transaction |

**Special cases:** CANCEL and VOID transactions are allowed to have zero items.

---

## SLFTTP — Order Transaction Type

**Method:** `MapTransTypeSLFTTP()`

| Incoming transactionType | SLFTTP | Condition |
|--------------------------|--------|-----------|
| SALE | **04** | Any item priceVehicle contains "EMP" (employee discount) |
| SALE | **01** | Default (no employee discount) |
| RETURN | **11** | |
| ADJUSTMENT | **11** | Price adjustment — stays 11 on *both* the return and the re-sale line |
| AR_PAYMENT | **43** | |
| VOID | **87** | |
| POST_VOID | **88** | |
| EXCHANGE | **11** | Exchange return leg — maps exactly like a RETURN (MIM-11664) |
| NONMERCH, SERVICE, CANCEL | **01** | Default fallback (logs a warning) |

### Exchanges (MIM-11664)

An exchange arrives as two payloads, and each is mapped on its own:

| Leg | Identified by | Mapping |
|-----|---------------|---------|
| Return | `transactionType` = `EXCHANGE` (subType `EXCHANGE_WITH_RECEIPT`) | Identical to a RETURN with receipt: `SLFTTP`/`SLFLNT` 11, `SLFQTN` `-`, `SLFRSN` `RRT0` + reason, original-transaction fields from `references.originalEvent`, `SLFRFD` blank |
| Sale | `transactionType` = `SALE` **and** `order.externalIds` has `TACTILL` / `EXCHANGE` | A normal sale, except the SKU line's `SLFRFD` = the `MMS` entry of `references.correlationIds` (the return leg, e.g. `617000850507`), padded to 16. Eco fee and tax lines stay blank |

Both legs carry the `TACTILL` / `EXCHANGE` marker, so the transaction type is what separates them.
RIMTNF is a straight passthrough on both legs: each carries MI for the smaller of the returned and
purchased value, and the balance is an ordinary tender on the leg it belongs to.

An `EXCHANGE` with any other subType (no receipt) is out of scope; it logs a warning and maps as a
return, with zeros for the original transaction when `originalEvent` is absent.

### Void Payment (MIM-11904)

A void payment arrives as a return (`transactionType` `RETURN`, subType `RETURN_WITH_RECEIPT`) whose
`order.externalIds` has `TACTILL` / `VOID PAYMENT`. It maps exactly like a return with receipt, except
that **every** RIMSLF line of the transaction (SKU, eco fee and tax lines) gets `SLFRFD` = `void payment`,
padded to 16. That replaces any SODA / Endless Aisle / Web Tendering reference on those lines. RIMTNF is
unchanged (`TNFTTP` 11 with the negative amount, as on MIM-10613). The marker on a non-return is ignored.

---

## SLFLNT — Line Type

**Method:** `MapTransTypeSLFLNT()` — uses 3 boolean flags in priority order.

### For SALE Transactions

| Priority | Condition | SLFLNT |
|----------|-----------|--------|
| 1 | Employee discount (priceVehicle contains "EMP") | **04** |
| 2 | Gift card tender present | **45** |
| 3 | Customer ID exists | **02** |
| 4 | Default | **01** |

### For RETURN and EXCHANGE (return leg) Transactions

| Priority | Condition | SLFLNT |
|----------|-----------|--------|
| 1 | Gift card tender present | **45** |
| 2 | Customer ID exists | **12** |
| 3 | Default | **11** |

### For ADJUSTMENT Transactions (price adjustment)

A price adjustment returns an already-purchased item at its original price and re-sells it at
the adjusted price in the same transaction, so each adjusted SKU produces **two** order lines.
`SLFTTP` is `11` on both; only `SLFLNT` differs.

| Line | SLFLNT | Notes |
|------|--------|-------|
| Return leg (original price) | **11** | Prints per the returns mapping — `SLFQTN`/`SLFEXN` `-`, `SLFADC`/`SLFADP`/`SLFOVR` pinned to zeros |
| Re-sale leg (adjusted price) | **01** | Prints per the sales mapping |
| Either leg, EPP coverage item | **21** | The EPP override wins; the sign fields differentiate the two legs |

The legs are paired on `parentLineId` — the re-sale leg's `parentLineId` is the return leg's
`lineId`, and both carry the same SKU. See *Adjustment Leg Pairing* below.

### Other Transaction Types

| transactionType | SLFLNT | Notes |
|-----------------|--------|-------|
| VOID | **87** | Same as SLFTTP |
| POST_VOID | **01** | Note: SLFTTP is 88, but SLFLNT is 01 |
| Everything else | **01** | Default |

---

## SODA, Endless Aisle and Web Tendering Override (Item-Level)

All three are detected from `item.altIds` — an entry with `type = "sodaType"` whose `value` is
`SODA`, `ENDLESS_AISLE` or `WEB_TENDERING`. `sodaType` carries one value per item, so the three are
mutually exclusive, and only the matching item is affected; other items in the same transaction keep
their normal mapping.

| `sodaType` | SLFLNT | Notes |
|------------|--------|-------|
| `SODA` | **30** | `SLFRFD` = the raw `sodaRef`, padded to 16 |
| `ENDLESS_AISLE` | **42** | See below |
| `WEB_TENDERING` | **30** | See below. Shares line type `30` with `SODA` but reaches it by a separate, much narrower branch |

**Endless Aisle** (CR *RONA TSP Mapping Changes*, MIM-7509 / MIM-8070) presents an in-store web
order as a single line carrying the web order total:

| Field | Value |
|-------|-------|
| `SLFLNT` | `42` |
| `SLFSKU` | `000000000` — forced; the refund payload sends `999999999` |
| `SLFQTY` | `000000100` — always absolute quantity 1 |
| `SLFORG` / `SLFORT` / `SLFSEL` / `SLFEXT` | The absolute web order total, from `extendedPrice` (falling back to `unitPrice`). **Not** `originalUnitPrice`, which the sale capture sends as `0.00` |
| `SLFTX1`–`SLFTX4` | `N` — an EA line is untaxed |
| `SLFRFD` | 5-digit `storeId` + rightmost 10 digits of `sodaRef`. That is 15 characters in a 16-char field, so it is right-padded with one space |
| `SLFPVC` / `SLFREF` | Forced `REG` / `ORG` — an EA order is always a regular-price sale, so whatever `priceVehicle` OREA sends is ignored |
| `SLFADC` / `SLFADP` / `SLFOVR` | `0000` / 9 zeros / 9 zeros — all consequences of the forced `REG:ORG` |

`SLFTTP` follows the transaction as usual (`01` sale, `11` refund), and the refund direction —
`SLFQTN`, `SLFEXN`, `SLFRSN`, `TNFTTP`, `TNFAMN` — needs no Endless-Aisle-specific handling; the
standard return mapping already produces it.

> The payload also carries `lineBusiness.detailType = "42"` on EA items. It is **deliberately
> ignored**: keying off `sodaType` keeps detection identical in shape to every other flow, whereas
> `detailType` was introduced for Endless Aisle alone (confirmed with Rona 08/12/26).

**Web Tendering** (MIM-10971) is an in-store payment against, or refund of, a web order. Unlike the
two branches above it changes **only three fields** — the ticket scopes itself to those and states
everything else stays as it is, so SKU, quantity, tax flags, price vehicle and reason code all keep
their normal merchandise mapping:

| Field | Sale | Refund |
|-------|------|--------|
| `SLFLNT` | `30` | `30` |
| `SLFORG` | Money due, from `pricing.priceOverride.overrideUnitPrice`. Always emitted — zeros when nothing is due, which is the normal case on a fulfilment | `000000000`, pinned by the ticket even though the payload carries a negative override price |
| `SLFRFD` | The tender's `invoiceNumber`, padded to 16 | Same as sale |

`SLFTTP`/`TNFTTP` (`01` sale, `11` refund) and `TNFFCD` = `PL` already fall out of the standard
handling and needed no Web-Tendering-specific code.

`SLFRFD` comes from `transaction.tenders[0].card.emv.tags.invoiceNumber`, which arrives as exactly
the 15 digits the field wants (5-digit SODA store + 8-digit order + 2-digit sequence, e.g.
`005010240353400`), so it is padded to 16 with one trailing space rather than composed from parts —
the same shape as the Endless Aisle `SLFRFD` above.

> Web Tendering items **also** carry `altIds` `sodaRef` holding the identical value, and
> `lineBusiness.detailType = "30"`. The ticket names the tender's `invoiceNumber`, so that is what is
> read; the two agree in every capture supplied. See [Open_Questions.md](Open_Questions.md) for the
> robustness question this leaves open.

---

## EPP Coverage Override (Item-Level)

If an item has attribute `x-epp-coverage-identifier = "9"`, **both SLFTTP and SLFLNT are overridden to "21"** for that specific item record only. Other items in the same transaction are unaffected.

---

## Adjustment Leg Pairing

On an ADJUSTMENT the two halves of each adjusted SKU are linked by the payload itself: the
**re-sale leg's `parentLineId` is the return leg's `lineId`**, and both ends carry the same SKU.

`parentLineId` is overloaded — on an EPP coverage item it points at the SKU being covered — so a
link only counts as an adjustment pair when **both ends share a SKU**, which an EPP plan and the
item it covers never do. Adjustment re-sale legs are excluded from the EPP parent/child reorder
for the same reason.

Do **not** infer the pairing from SKU alone or from pricing signs:

| Inference | Fails when |
|-----------|------------|
| Match on SKU | One SKU is adjusted twice in a transaction — the pairs cross-contaminate and a pair's two legs end up disagreeing |
| Return leg = negative price | A leg repriced to or from `$0` has no sign, so **both** halves print as sale lines and the refund disappears |
| Return leg = negative quantity | Real captures carry a **positive** quantity on the return leg |

The pricing-sign test survives only as a fallback for an adjustment item that carries no usable
`parentLineId` link.

---

## TNFTTP — Tender Transaction Type

Set to the **same value as SLFTTP** — passed directly from `mappedTransactionTypeSLFTTP` into `CreateBaseTenderRecord()`.

| SLFTTP | TNFTTP | Description |
|--------|--------|-------------|
| 01 | 01 | Regular sale |
| 04 | 04 | Employee sale |
| 11 | 11 | Return |
| 43 | 43 | AR Payment |
| 87 | 87 | Void |
| 88 | 88 | Post-void |

---

## Transaction-Type-Dependent Fields

### TNFESI — Employee Sale ID

| TNFTTP | TNFESI | Rule |
|--------|--------|------|
| 04 | `#####` | 5 hash marks for employee sales |
| All others | *(blank)* | Empty |

### SLFQTN — Quantity Negative Sign

Evaluated **per line**, not per transaction (an ADJUSTMENT carries return and sale lines together).

| Line | SLFQTN | Rule |
|------|--------|------|
| Any line of a RETURN or EXCHANGE | `-` | Negative quantity for returns |
| ADJUSTMENT return leg | `-` | The return half of a pair |
| ADJUSTMENT re-sale leg | *(blank)* | The sale half of a pair |
| All others | *(blank)* | Positive quantity |

Amount fields themselves stay **positive** on every line; the return is signalled by the sign
columns (`SLFQTN`, `SLFEXN`, `TNFAMN`), never by embedding a `-` in the value.

**Tax lines always leave `SLFQTN` blank**, returns included — a tax line has no quantity to sign
(`SLFQTY` is the constant `000000100`), so the direction rides on `SLFEXN` alone. The eco-fee
`83` line is *not* a tax line for this purpose: it carries a real SKU and follows the SKU-line
rule above.

### SLFSLN — Sell Price Negative Sign

**Always blank.** Not on tax lines (v1.0.96) and not on SKU lines either (v1.0.102). ORAE sign
conventions vary between captures — the no-receipt return capture sends a negative `unitPrice`
where the with-receipt one sends positive — so a computed sign leaked a `-` into this field on
some returns and not others. `SLFQTN` and `SLFEXN` carry the direction.

### SLFRSN — Reason Code (16 chars, right-padded)

| Condition | SLFRSN | Notes |
|-----------|--------|-------|
| transactionType = RETURN | `RRT0` + `items[n].return.reason` | e.g. `RRT00204` |
| transactionType = ADJUSTMENT | `POV0` + `items[n].return.reason` | e.g. `POV01502` — on **both** legs of the pair; a leg with no reason of its own takes its partner's |
| transactionType = VOID | `VOD0` | Void reason |
| priceVehicle = "OVD:OVR" | `POV0` + override reason | e.g. `POV01504` |
| priceVehicleCode = "MAN" | `IDS0` + override reason | Manual discount |
| None of above | 16 spaces | Default blank |

⚠️ The field is a fixed 16 and the reason is payload-supplied, so the result is **truncated**, not
just padded. An over-long value would fail `RecordSetValidator`, and the production subscriber
ACKs and drops a failing message — the whole transaction would be lost rather than retried.

### SLFOTS/SLFOTD/SLFOTR/SLFOTT — Original Transaction Fields

These identify the **original sale** being returned against, sourced from
`references.originalEvent` — not from the current event.

| SLFTTP | SLFOTS | SLFOTD | SLFOTR | SLFOTT |
|--------|--------|--------|--------|--------|
| 01, 04, 43 (Sale/Employee/AR) | `00000` | `000000` | `000` | `00000` |
| 11, `RETURN_WITH_RECEIPT` | `originalEvent.storeId` | `originalEvent.businessDay` | `originalEvent.registerId` | `originalEvent.sequenceNumber` |
| 11, `RETURN_NO_RECEIPT` | `00000` | `000000` | `000` | `00000` |
| 87, 88 (Void/Post-Void) | Store ID | Transaction date | Register ID | Sequence number |

`SLFOST` (Original Store) follows the same rule: `originalEvent.storeId` on a with-receipt
return, `00000` otherwise. **Tax lines always print zeros** for all five fields except on
VOID/POST-VOID, which keep the current-event values.

---

## SLFTX1–SLFTX4 — Charged-Tax Flags (SKU Lines)

**Method:** `ParseItemTaxes()`

Set from each tax's **own** `jurisdiction.region`, not the store's province — the same principle as
the tax-line bucketing below. Keying off the store sent a Quebec purchase returned at an Ontario
store through the Ontario rate split, setting `SLFTX4` where `SLFTX1`/`SLFTX2` belonged.

| Tax jurisdiction | Flag | Meaning |
|------------------|------|---------|
| `PQ`, `BC`, `MB`, `SK` | `SLFTX1` | Provincial sales tax (PST/QST) |
| `FED` | `SLFTX2` | Federal GST |
| `HON` | `SLFTX3` | Ontario full HST (13%) |
| `HON1` | `SLFTX4` | Ontario partial HST (5%) |
| `HNB`, `HNF`, `HNS`, `HPE` | `SLFTX1` + `SLFTX2` | Atlantic HST (harmonized) |

Unset flags print `N`, never blank. Notes:

- **Region-less taxes keep the historical heuristics** (rate split in ON, tax-type switch
  elsewhere). This is deliberate: the flag path and the tax-line path disagreed on the ambiguous
  case — the line defaulted to `HON1`, the flag to full HST — so routing everything through one
  classifier would silently flip `SLFTX3`→`SLFTX4` on existing Ontario output.
- **A zero tax amount is skipped; a negative one is not.** Return taxes are negative but *were*
  charged on the original sale, so they must still set their flag.
- **`taxExempt = true` entries are skipped** entirely.
- **A manually exempted tax is marked with a letter on its own flag.** A tax carrying
  `status="A"` was waived at the register. It arrives zeroed, so the loop above leaves its flag at
  `N` — indistinguishable from a tax that never applied. The flag is therefore overwritten after
  the loop, using the waived tax's own `jurisdiction.region` to pick it (`FED` → `SLFTX2`,
  `PQ`/`BC`/`MB`/`SK` → `SLFTX1`):

  | `taxExemption.program` | Marker |
  |------------------------|--------|
  | `FIRST_NATION`, `FIRST_NATION_PARTIAL` | `"O"` |
  | anything else (`PST_ONLY`, `PROVINCIAL_GOVERNMENT`, …) | `"E"` |

  Only a SKU with a waived tax is marked, so untaxed items on an exempt cart stay `N`. A waived tax
  in an unrecognised bucket is left alone rather than guessed at.

  | Capture | Programme | Waived | Result |
  |---------|-----------|--------|--------|
  | QC 2227 | `FIRST_NATION_PARTIAL` | QST | `SLFTX1="O"`, `SLFTX2="Y"` |
  | BC 0234 | `PST_ONLY` | PST | `SLFTX1="E"`, `SLFTX2="Y"` |
  | BC 0240 (mask) | `PST_ONLY` | PST | `SLFTX1="E"`, `SLFTX2="N"` |
  | AB 344 | `PROVINCIAL_GOVERNMENT` | GST | `SLFTX1="N"`, `SLFTX2="E"` |
  | BC *(synthetic)* | `FIRST_NATION` | GST + PST | `SLFTX1="O"`, `SLFTX2="O"` |

- **The marker scheme applies to QC, BC, AB, MB and SK only.** Everywhere else — Ontario, the
  Atlantic HST provinces, and any unrecognised `taxArea` — keeps `SLFTX3 = "O"`. Ontario shipped
  first (MIM-10106) and records the exemption in `SLFTX3` whichever tax was waived; that output is
  in production, so it is left exactly as it was, and the live 07/13 capture is committed as a
  baseline so the two schemes cannot drift into each other. A province with no rule of its own
  keeps `SLFTX3` for the same reason it is safer: the marker switch covers only the `FED` and
  provincial-PST buckets, so an Atlantic HST exemption routed through it would set no flag at all
  and the exemption would vanish.

  ⚠️ MB and SK have no capture and are not named in MIM-10984. They are included on the grounds
  that they are structurally identical to BC — an inference, not a requirement. See
  [Open_Questions.md](Open_Questions.md).

- **`SLFTE1`/`SLFTE2`/`SLFTEN` are sourced per province**, independently of the flags, on every
  merchandise SKU line of an exempt transaction. A field with no role in a province is blanked
  rather than filled from a source that happens to be present:

  | Province | `SLFTE1` | `SLFTE2` | `SLFTEN` |
  |----------|----------|----------|----------|
  | ON | `taxExemption.certificateId` | `x-tax-exemption-band` | `x-tax-exemption-customerName` |
  | QC, BC | `taxExemption.certificateId` | *(blank)* | *(blank)* |
  | AB | *(blank)* | `x-tax-exemption-band` | *(blank)* |

- **A return of an exempt sale carries no exemption at all.** The return payload repeats neither
  `qualifiers.isTaxExemptTransaction` nor `taxExemption`, and its tax array contains only the taxes
  actually charged. `SLFTX1-4` therefore print `Y`/`N` as on any return and the three `SLFTE` fields
  are blank, while the surviving flags still match the original sale.

- **Tax lines themselves always carry `SLFTX1-4 = N`** — the flags describe the SKU.

---

## Tax Line Type Mapping (SLFLNT for Tax Records)

**Methods:** `ClassifyTaxBucket()` then `MapTaxAuthToLineType()`

Each item tax is bucketed by **its own `jurisdiction.region`**, not by the store's province, and
one aggregate line is emitted per bucket. This matters for cross-region transactions — an Ontario
store refunding a Quebec purchase carries `FED`/`PQ` taxes that must print as `XG`/`XQ` under
their own authorities, not collapse into the store province's `XI`/`HON1`.

A tax with no recognised region falls back to the store province's historical heuristics (rate
split in ON, type/rate split in GST+PST provinces, single GST line in AB), so same-region
behaviour is unchanged. Note the precedence: **region wins over rate**, the reverse of the
pre-v1.0.98 logic, which matters only for a payload whose region and rate disagree.

| Tax Authority Code | SLFLNT | Description |
|--------------------|--------|-------------|
| BC | XR | BC PST |
| FED | XG | Goods and Services Tax (GST) |
| HNB | XN | HST New Brunswick |
| HNF | XF | HST Newfoundland |
| HNS | XV | HST Nova Scotia |
| HON | **XH** | HST Ontario |
| HON1 | XI | HST Partial Ontario |
| HPE | XP | HST Prince Edward Island |
| MB | XM | Manitoba PST |
| PQ | XQ | Quebec Provincial Tax |
| SK | XS | Saskatchewan PST |
| Default | XH | Falls back to HST Ontario |

---

## Detection Methods

| Method | What It Checks | Impact |
|--------|---------------|--------|
| `HasEmployeeDiscount()` | Any item priceVehicle contains "EMP" | SLFTTP → 04, SLFLNT → 04 |
| `HasGiftCardTender()` | Any tender method = "GIFT_CARD" | SLFLNT → 45 |
| `GetCustomerId()` | Customer ID token exists | SLFLNT → 02 (sale) or 12 (return) |
| `GetEPPCoverageIdentifier()` | Item attribute `x-epp-coverage-identifier` = "9" | Both SLFTTP & SLFLNT → 21 per item |
| `AdjustmentPairing.Build()` | ADJUSTMENT items linked by `parentLineId` sharing a SKU | Identifies each pair's return vs re-sale leg |
| `IsReturnLine()` | Whole transaction is a RETURN, or this item is an adjustment return leg | Per-line return treatment (signs, pinned price fields) |
| `IsItemWebTendering()` | Item `altIds` has `type="sodaType"`, `value="WEB_TENDERING"` | SLFLNT → 30, plus SLFORG and SLFRFD |
| `IsVoidPayment()` | Return with `order.externalIds` `TACTILL` / `VOID PAYMENT` | SLFRFD → `void payment` on every RIMSLF line |

---

## SLFSPS — Salesperson (5 digits, right-justified)

**Source:** the **last 5 digits** of `actor.cashier.loginId`, zero-padded when shorter.

| `loginId` | `SLFSPS` |
|-----------|----------|
| `6005100` | `05100` |
| `6006523` | `06523` |
| `2` | `00002` |

The register is **never** used, and truncation takes the last 5 characters, not the first. Both of
those were wrong before v1.0.111 (MIM-11158):

- `Workstation.RegisterID` was substituted whenever the register id started with `8`, on the
  assumption that meant self-checkout. An ACO transaction rings on register 85 too, so every
  register-85 transaction printed the till instead of the person.
- `PadNumeric` truncates *leading* characters, so a 7-digit `loginId` lost its last two digits
  rather than its first two. This was broken independently, on registers the heuristic never touched.

This is ACO-wide — any sale or return, not a Web Tendering concern, though that is where it surfaced.

---

## Complete Mapping Flow

```
Input: transaction.transactionType
  |
  ├─ HasEmployeeDiscount() ──► bool
  ├─ HasGiftCardTender()   ──► bool
  ├─ GetCustomerId()       ──► bool
  |
  ├─► AdjustmentPairing.Build()  (ADJUSTMENT only)
  |     └─► return leg / re-sale leg per adjusted SKU
  |
  ├─► MapTransTypeSLFTTP(type, empDiscount)
  |     └─► SLFTTP (01, 04, 11, 43, 87, 88)   [ADJUSTMENT → 11 on every line]
  |           └─► TNFTTP (same value)
  |                 └─► TNFESI ("#####" if 04)
  |
  ├─► MapTransTypeSLFLNT(type, empDiscount, giftCard, customerId)
  |     └─► SLFLNT (01, 02, 04, 11, 12, 45, 87)
  |           └─► ADJUSTMENT re-sale leg overridden to 01
  |
  ├─► Per item: EPP override check
  |     └─► If EPP="9": SLFTTP=21, SLFLNT=21
  |
  ├─► Per line: IsReturnLine()
  |     └─► SLFQTN/SLFEXN "-", SLFADC/SLFADP/SLFOVR pinned to zeros
  |
  ├─► SLFRSN (type + priceVehicle + return.reason, truncated to 16)
  └─► SLFOTS/OTD/OTR/OTT (zeros for sale; references.originalEvent for a
        with-receipt return; zeros for no-receipt; zeros on tax lines)
```
