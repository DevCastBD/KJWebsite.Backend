<!-- phase: WRAP-UP | branch: Feature/issue-270-reporting-schedules | tasks: 7/8
     base: 69f13dc | updated: 2026-12-01
     next: PR text (Codex), commit locally, ask before push -->
# Plan: reporting schedules order, failure details, update and restart (#270)
## Tasks
- [x] List order stated and applied (Active, day, hour, CreatedAt, Id, in memory)
- [x] Failure fields (LastAttemptAt, LastFailureCode, LastFailureReason) set at the scheduler success/failure fork, fixed reasons, new EF migration
- [x] Per-recipient lastDelivery in the schedule view
- [x] PATCH update (day, hour, formats) with the next-run rules; POST restart
- [x] Tick reloads the schedule before recording its outcome (edit during a tick not overwritten)
- [x] Tests, Reporting Postgres migration test, docs, openapi.v1.yaml
- [x] Full suite on Postgres, format, exporter verify, mutations, independent review, live proof
- [ ] PR text (Codex), commit locally, ask before push
## Tests
- High blast radius (scheduler state, permissions, migration): dotnet test, format, mutations, live.
## Files
- ReportingService/{Reports/ReportEndpoints.cs,Reports/ReportScheduler.cs,Data/Entities/ReportEntities.cs,Data/ReportingDbContext.cs,Data/Migrations/*}, tests/IntegrationTests (reporting), openapi.v1.yaml, docs/REPORTING_ENGINE.md
