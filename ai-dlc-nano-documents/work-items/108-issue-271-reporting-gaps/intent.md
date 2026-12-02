# Reporting: fix Bengali file names, validate saved metrics and clarify creator identity (#271)
- Source: issue #271 (DevCastBD/KJWebsite.Backend), labels bug, backend, area:reporting, priority:low
- Type: bug (three small gaps)
## Request
- A report file name keeps only ASCII letters and digits, so a Bengali name becomes dashes (the name itself is stored fine).
- Saving an aggregate-series report with an unknown metric key returns 201.
- createdBy is the user id (sub claim), so a screen cannot show who saved a report.
## Decisions
- Creator: add createdByName stored at save time (token name claim, else email); createdBy stays the id; nullable column plus migration; audit log unchanged (user confirmed 2026-12-01)
- Metric check: accept a metric in a complete static list of emitted names OR already present in the warehouse; a drift test guards the list (user confirmed 2026-12-01)
- Save-time check on aggregate-series only; metric trimmed and compared exactly; the 400 starts with "metric" and never lists names
- REVISED after review: a finance-prefixed metric from a caller without finance.view is always 403 (known or not), so the status code reveals no finance name; every other unknown name is 400
- Shared Unicode file-name helper in BuildingBlocks Exports: NFC, keep letters, digits and their combining marks, collapse the rest to one dash, byte cap, "report" fallback
## Out of scope
- Metric check on run overrides and schedule create, createdBy on runs/schedules/recipients, real display names from Auth, zip entry names, the frontend change.
## Follow-ups
- Schedule create does not call Resolve at all (keys, window and metric are only checked at run time).
- GET /aggregates?metric=donations.* returns finance values with only reporting.view (no finance.view check): check whether intended (security).
- A non-series template with a 2000+ character parameter overflows ParametersJson varchar(2000): 500 on Postgres.
- Frontend window.ts checks finance prefixes on the metric as typed: confirm it trims.
- Names made of one very long unseparated text element reduce to the fallback `report`.
