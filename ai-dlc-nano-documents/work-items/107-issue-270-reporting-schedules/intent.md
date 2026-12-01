# Reporting schedules: stable ordering, failure details and update support (#270)
- Source: issue #270 (DevCastBD/KJWebsite.Backend), labels enhancement, backend, area:reporting, priority:medium
- Type: feature (API enhancement)
## Request
- The schedule list has no ORDER BY, so its order can change between calls.
- A schedule shows only a failure count: no reason, no time of the last attempt, no per-recipient delivery result.
- A schedule cannot be edited (day, hour, formats) or restarted after a stop.
## Decisions
- Update changes day, hour and formats only; parameters stay fixed (user confirmed 2026-12-01)
- List order: Active first, then DayOfMonth, HourUtc, CreatedAt, Id, in memory (same as the frontend stopgap)
- Failure info: LastAttemptAt, LastFailureCode, LastFailureReason as a fixed non-sensitive sentence, never the exception text
- Per-recipient lastDelivery (sent or failed, with time) from the latest report_delivery; null means pending
- Update is PATCH, restart is POST /restart; a failing schedule keeps its pending retry when day/hour change
- The tick reloads the schedule before recording its outcome so an edit made during a tick is not overwritten
- Review changes: a format change while failing is stored but the retry reuses the existing files (no duplicate mails); the period last delivered completely is stored on the schedule (LastDeliveredPeriod) and an edit or restart never lands on the same period twice; an edit never moves a pending run past its month; a due schedule is reloaded and skipped when stopped
## Out of scope
- Editing parameters, mail provider configuration, the frontend change, an ETag or concurrency token, a scheduler lock.
## Follow-ups
- A zero-recipient schedule counts as delivered (existing behaviour).
- A late run generates the period current when it runs, not the period of its slot (existing).
- A period delivered only in part is mailed again to everyone after a stop, edit and restart before its retry completes.
- One failing schedule can end the whole tick; a PATCH or restart racing a tick has no concurrency token.
- The list view loads every delivery of the schedule, and report_runs has no ScheduleId index.
- report_deliveries.Error is audited without an exclusion (worker writes are not audited today).
