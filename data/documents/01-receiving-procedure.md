# Inbound Receiving Procedure (SOP-REC-01)

Kestrel Bay Logistics — Kestrel Bay Distribution Centre (KBDC). Owner: Inbound Operations Manager. Version 4.2.

## Purpose and scope

This procedure describes how inbound freight is checked, counted, recorded and put away at KBDC. It applies to every inbound delivery on dock doors R1 to R6, whether it arrives by full truckload, parcel carrier or supplier collection. It covers standard goods, temperature-controlled goods and cross-dock freight. Damaged freight and hazardous materials have their own procedures (SOP-DMG-02 and SOP-HAZ-05); this document explains only the first steps a receiver takes before handing over to those procedures.

## Roles

- **Receiving Clerk** — checks documents, counts goods, posts the receipt in the WMS.
- **Forklift Operator** — unloads and performs putaway.
- **Inbound Supervisor** — resolves exceptions, approves variances, is the escalation point for seal problems.
- **Inventory Control** — reconciles receipt discrepancies with Purchasing.

## Appointments and arrival

Every delivery must hold a dock appointment. Appointment windows are 60 minutes long. A truck that arrives more than 30 minutes after the end of its window is not unloaded automatically; the Inbound Supervisor rebooks it into the next free slot, and the carrier is told that the rebooking may take up to one business day. A truck that arrives early is unloaded only if a door is free and the Supervisor agrees.

Each delivery should have an Advance Shipping Notice (ASN) in the WMS. A delivery with no ASN may still be received, but the Receiving Clerk must create a manual receipt and flag it as "No ASN" so Purchasing can follow up with the supplier. Repeated missing ASNs count against the supplier's scorecard (see SOP-SUP-07).

## Dock check before unloading

1. The driver presents the delivery note or bill of lading (BOL).
2. The Receiving Clerk compares the seal number on the trailer door with the seal number written on the BOL, and photographs the seal.
3. If the seal is intact and matches, the trailer is opened and unloading starts.
4. If the seal is broken, missing or does not match the BOL, the trailer is **not** opened. The Clerk calls the Inbound Supervisor, who decides whether to refuse the load or open it in the presence of the driver and a second KBDC employee. Photographs are taken at every stage.

## Counting and checking

Pallets are counted blind: the Receiving Clerk counts what is physically there before looking at the quantity on the ASN, so that the count is not biased by the expected figure.

- **Standard items:** pallet count and a carton-count spot check on at least one pallet in every five.
- **High-value items** (unit value above $200): full carton-level count of every pallet.
- **Serialised items:** every serial number is scanned. Any serial that does not match the ASN is held for the Supervisor.

### Quantity tolerance

For non-serialised bulk goods, a difference of up to 2% between the counted quantity and the ASN quantity is accepted automatically, and the receipt is posted at the counted quantity. A difference above 2% must be approved by the Inbound Supervisor before the receipt is posted. For serialised and high-value items there is no tolerance: any difference is escalated.

Over-deliveries are not put away until Purchasing confirms whether the surplus will be kept. Surplus stock sits in the staging area marked with a yellow "HOLD — OVER" tag.

## Quality and condition checks

While counting, the Receiving Clerk looks at the outer packaging of each pallet and carton for crushing, wetness, torn wrapping, leaking fluids and broken pallets. Anything abnormal is treated as a possible damage case:

- The exception is written on the driver's delivery receipt **before the driver leaves**, with the words "received with exception" and a short description. A clean signature on a delivery with visible damage can make a carrier claim impossible later.
- Photographs are taken (see SOP-DMG-02 for the required set).
- The affected goods are moved to the general quarantine cage Q-1. They are not put away and are not counted as available stock.
- A Damage Report is opened in the WMS; the deadlines for that report and for notifying the carrier are in SOP-DMG-02.

## Temperature-controlled goods

Chilled goods must be stored between 2°C and 8°C. On arrival the Receiving Clerk reads the trailer temperature log and probes at least one carton on the first pallet and one on the last pallet. If any probe reads above 8°C, or the log shows the trailer was above 8°C for more than 30 minutes, the goods are rejected and held on the dock under the Supervisor's control; the supplier and Quality are notified the same day. Accepted chilled goods must reach the cold room within 2 hours of the trailer opening.

## Hazardous materials on inbound loads

If the delivery paperwork shows a UN number, or the cartons carry hazard diamonds, the Clerk stops and checks that the supplier's dangerous goods declaration is attached. Hazardous goods are moved to hazmat store HZ-1 within 30 minutes of unloading by a certified Hazmat Handler. They are never put in the general quarantine cage. If a hazardous package is leaking, the Clerk does not touch it and follows the spill procedure in SOP-HAZ-05.

## Posting the receipt and putaway

When counts are agreed, the Receiving Clerk posts the receipt in the WMS. The system generates a Goods Received Note (GRN) number, which is written on the delivery paperwork and filed with it. Standard goods must be put away within 4 hours of the receipt being posted. Temperature-controlled goods follow the 2-hour rule above.

Goods that are needed for open customer orders can be cross-docked: the receipt is posted, and the goods go straight to the outbound staging lane named by the WMS, bypassing putaway. Cross-dock freight must still go through every check in this document.

## Discrepancy reporting

Any variance, shortage, over-delivery, wrong item or damage is entered as a discrepancy on the GRN. Inventory Control sends the discrepancy report to Purchasing within 1 business day of receipt. Purchasing owns the conversation with the supplier about credit, replacement or chargeback.

## Records

The following are kept for 3 years: BOL and delivery note, seal photographs, GRN, discrepancy report, temperature logs. Records for hazardous goods are kept for 5 years.

## Revision history

| Version | Change |
|---|---|
| 4.0 | Introduced blind counting and the 2% tolerance rule |
| 4.1 | Added temperature probe requirements |
| 4.2 | Clarified that an unsigned-exception delivery receipt must be annotated before the driver leaves |
