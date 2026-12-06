# Dispatch and Outbound Shipping (SOP-OUT-06)

Kestrel Bay Logistics — KBDC. Owner: Outbound Operations Manager. Version 3.9.

## Purpose and scope

This procedure explains how customer orders are picked, packed, staged, loaded and handed to carriers at KBDC. It covers outbound dock doors D1 to D8, the daily cut-offs and carrier departure times, quality checks, temperature-controlled shipments and shipment exceptions. Hazardous orders follow additional rules in SOP-HAZ-05.

## Daily timetable

| Time | Event |
|---|---|
| 06:00 | Wave planning releases the first pick waves |
| 16:00 | Order cut-off for same-day dispatch (general goods) |
| 14:00 | Order cut-off for same-day dispatch of hazardous goods |
| 17:30 | Carrier manifests are closed |
| 18:00 | Last scheduled truck departure |

An order that arrives after its cut-off ships on the next working day. A customer can pay for an expedited release; this is authorised only by the Outbound Operations Manager and is never granted for hazardous goods.

## Picking

Pickers follow WMS tasks on radio-frequency scanners. Every item is scanned at the pick face and every pick confirms the location, the SKU and the quantity. The aim is **99.8% pick accuracy**, measured as the share of order lines with no error found by checking or by customer claim.

Picking rules:

- Pick the oldest stock first (FEFO for dated goods, FIFO otherwise). The WMS directs the picker to the correct lot.
- Never pick from a location marked "HOLD" or from a quarantine location.
- If the pick face is empty, the picker reports a short pick on the scanner; the WMS raises a count task (SOP-INV-04) and offers a replenishment or alternative location.
- Heavy items are picked first and placed at the bottom of the pallet or cart.

## Quality check

Orders with a total value above **$5,000**, and every order for a new customer's first shipment, receive a second-person check before packing: a different employee scans each line again and confirms the quantity. Differences are corrected before the order moves on. Other orders are sampled, with at least one in twenty checked at random.

## Packing and labelling

The Packer selects a carton or pallet configuration suggested by the WMS. Void fill is used so that goods cannot move. Fragile goods carry fragile labels and are never placed under heavy goods. Each carton gets a shipping label, and pallets get an SSCC label on two adjacent sides.

Pallet limits for outbound pallets:

- Maximum height **1.8 metres**, including the pallet.
- Maximum weight **1,000 kg**.
- Stretch-wrapped at least five turns at the base and three at the top.

Goods found damaged at the pack bench are replaced from stock, and the damaged item is processed under SOP-DMG-02.

## Staging and loading

Packed orders are moved to the staging lane assigned to the carrier's door. The Loader checks the carrier's trailer before loading: clean, dry, free of odours, no holes in the floor or roof. A trailer that fails the check is refused and the carrier is called.

During loading:

1. Heavy items go on the floor at the front, light items on top.
2. Pallets are secured with straps or load bars so they cannot shift.
3. A photograph of the loaded trailer is taken before the doors are closed.
4. A numbered seal is applied to the doors, and the seal number is written on the bill of lading (BOL) and in the WMS.
5. The driver signs the BOL. The Loader keeps a copy.

## Temperature-controlled shipments

Chilled orders are picked last, immediately before loading, so goods stay out of the cold room for as short a time as possible. The trailer must be pre-cooled to between 2°C and 8°C before loading begins, and the trailer temperature is logged at the start and end of loading. Loads above 8°C at the start of loading are refused. The temperature log is attached to the shipment record.

## Hazardous shipments

Hazardous orders have an earlier cut-off (14:00) and are packed only by certified Hazmat Handlers using approved packaging. The driver must carry the dangerous goods transport document, and only carriers on the approved list may collect them. See SOP-HAZ-05 for the complete requirements.

## Manifest closing and departure

The Dispatch Coordinator checks that every staged pallet has been scanned onto a trailer, then closes the carrier manifest at **17:30**. After the manifest closes, nothing can be added. The truck departs once the BOL is signed and the seal number is recorded. An order that missed the truck is moved to the next day's wave and the customer is told.

## Exceptions

- **Short shipment:** if an order ships with fewer items than ordered, Customer Operations contacts the customer within **2 hours** of the truck departing, and a back-order is created automatically.
- **Wrong item or wrong quantity found after dispatch:** reported to the Outbound Operations Manager; the customer can use the WRONG reason in the returns process (SOP-RET-03).
- **Carrier damage after pickup:** the customer's report is handled under SOP-RET-03 and the claim under SOP-DMG-02.
- **Missing or lost shipment:** Customer Service opens a trace with the carrier after 24 hours without a tracking update.

## Proof of delivery

The carrier must return proof of delivery (POD) within **24 hours** of delivery. Missing PODs are chased by the Dispatch Coordinator every day. The delivery date on the POD starts the 30-day returns window.

## Performance measures

Outbound reports daily: on-time dispatch rate, pick accuracy, orders shipped complete, and the number of loads refused by quality checks. A pick accuracy rate below 99.5% for a week triggers a root-cause review.

## Records

BOLs, seal numbers, loaded-trailer photographs, temperature logs and PODs are kept for 3 years. Hazardous shipping documents are kept for 5 years.

## Revision history

| Version | Change |
|---|---|
| 3.7 | Added second-person check for first shipments to new customers |
| 3.8 | Outbound pallet height limit set to 1.8 m |
| 3.9 | Short-shipment notice set to 2 hours |
