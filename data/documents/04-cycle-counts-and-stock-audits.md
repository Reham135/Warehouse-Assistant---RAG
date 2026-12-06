# Cycle Counts and Stock Audits (SOP-INV-04)

Kestrel Bay Logistics — KBDC. Owner: Inventory Control Manager. Version 3.1.

## Purpose and scope

This procedure explains how KBDC keeps its recorded inventory aligned with what is physically on the shelves. It covers continuous cycle counting, the annual physical count, how variances are investigated and approved, and the accuracy targets that Inventory Control is measured against. It applies to all stock locations in the building, including the cold room and quarantine areas, subject to the special rules below.

## Principles

- **Blind counting.** The counter sees the location and the item, but not the system quantity. Showing the expected quantity is the most common cause of confirmation bias.
- **Frozen locations.** While a location is being counted, nothing is picked from or put into it. The WMS blocks movements on a location that has an open count task.
- **Independent recount.** If a recount is needed, it is done by a different person from the first counter.
- **Fix the cause, not only the number.** A variance adjustment without a documented cause is not complete.

## Cycle count frequency (ABC classification)

Items are classified every quarter by annual consumption value.

| Class | Definition | Counted |
|---|---|---|
| **A** | Top 20% of SKUs by value, about 80% of stock value | Monthly |
| **B** | Next 30% of SKUs | Quarterly |
| **C** | Remaining 50% of SKUs | Twice a year |

In addition, the WMS generates a count task automatically whenever a pick fails because the location is empty ("short pick"), whenever a location goes negative, and after any adjustment above $1,000. Count tasks are released each morning and should be finished within the same shift.

## Annual physical count

Once a year, at the end of the fiscal year, KBDC closes for **two days** and every location is counted. Customer shipments are scheduled around the closure. Counting is done in teams of two with a supervisor per zone; every location is counted twice by different teams. Results are signed off by the Inventory Control Manager and Finance before the book inventory is adjusted.

## Variance thresholds and approval

After the count, the WMS compares the counted quantity with the recorded quantity.

1. **Within tolerance:** a variance of up to 1% of the line value, or $50, whichever is greater, is adjusted automatically. The adjustment is approved by the counter's supervisor.
2. **Outside tolerance:** the location is recounted by a different counter. If the recount agrees with the first count, the variance is confirmed.
3. **Still unresolved:** if two counts disagree with each other, or the confirmed variance remains outside tolerance, the Inventory Control Manager investigates. The investigation looks at recent receipts, picks, returns and moves for that SKU, mis-slotted stock in neighbouring locations, and unit-of-measure errors.
4. **Adjustment authority:** adjustments up to $1,000 are approved by the Inventory Control Manager. Adjustments above $1,000 also require Finance approval. Any adjustment on serialised goods must be approved by the Inventory Control Manager regardless of value.

Every adjustment needs a reason code: MISCOUNT, MISSLOT, RECEIPT ERROR, PICK ERROR, DAMAGE, THEFT SUSPECTED, or UNKNOWN. Repeated UNKNOWN adjustments in the same zone trigger a process review.

## Accuracy targets

Inventory Control reports location accuracy weekly: the percentage of counted locations where the physical quantity equalled the system quantity before any adjustment. The target is **99.5%**. If a zone falls below 98% for two consecutive weeks, the Inventory Control Manager must present a corrective plan to the Operations Manager.

## Special areas

- **Quarantine cage Q-1:** damaged stock is counted separately and is never included in available inventory. The count also verifies that nothing has stayed in Q-1 longer than the 14-day limit in SOP-DMG-02.
- **Cold room:** counted during the coolest part of the shift. The door must not be left open; counters work in teams of two and take warm-up breaks.
- **Hazmat store HZ-1:** counted only by certified Hazmat Handlers, with the correct PPE, and with the Site Safety Officer informed in advance. Counts of segregated hazardous goods are never combined with general counts.
- **Returns inspection area:** goods awaiting grading are counted, but are shown as "not available" until graded (SOP-RET-03).

## Receiving discrepancies versus stock variances

A difference found when goods arrive is a receiving discrepancy and is handled under SOP-REC-01 with Purchasing. A difference found later between the system and the shelf is a stock variance and is handled here. Inventory Control should not post receiving problems as stock adjustments; doing so hides supplier performance issues.

## Reports

Inventory Control publishes: weekly accuracy by zone, monthly adjustment value by reason code, and a quarterly list of the SKUs with the highest variance. The monthly report is reviewed by the Operations Manager.

## Records

Count sheets, recount results, adjustment approvals and investigation notes are kept for 5 years, in line with Finance requirements.

## Revision history

| Version | Change |
|---|---|
| 3.0 | Moved to blind counting and independent recount |
| 3.1 | Added automatic count task after adjustments above $1,000 |
