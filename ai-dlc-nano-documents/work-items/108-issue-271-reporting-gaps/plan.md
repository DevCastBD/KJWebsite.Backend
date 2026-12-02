<!-- phase: WRAP-UP | branch: Feature/issue-271-reporting-gaps | tasks: 7/8
     base: 315f26f | updated: 2026-12-02
     next: PR text (Codex), commit locally, ask before push -->
# Plan: Bengali file names, save-time metric check, creator name (#271)
## Tasks
- [x] ExportFileName helper in BuildingBlocks Exports; ReportService.Render uses it
- [x] Download Content-Disposition verified (filename*=UTF-8''); mail attachment NameEncoding UTF8
- [x] ReportMetrics list plus warehouse check in CreateAsync (aggregate-series, trimmed, 400 starts with metric, before the sensitive 403 only when unknown)
- [x] createdByName (nullable column, migration, view field, audit ignore) and the Postgres migration test update
- [x] Tests (helper units, Bengali download, metric cases, drift test, creator, audit unchanged), docs, openapi.v1.yaml
- [x] Full suite on Postgres, format, exporter verify, mutations, independent review
- [x] Live proof on the real stack (Bengali download via API and the Reports screen)
- [ ] PR text (Codex), commit locally, ask before push
## Tests
- Standard with high care (exposure, a migration): dotnet test, format, mutations, live.
## Files
- BuildingBlocks/Exports/ExportFileName.cs, ReportingService/{Reports/ReportService.cs,Reports/ReportEndpoints.cs,Reports/ReportScheduler.cs (mailer),Data/Entities/ReportEntities.cs,Data/ReportingDbContext.cs,Data/Migrations/*,Program.cs}, tests, docs/REPORTING_ENGINE.md, openapi.v1.yaml
