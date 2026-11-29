<!-- phase: WRAP-UP | branch: Feature/issue-268-public-project-status | tasks: 6/7
     base: cb9ce55 | updated: 2026-11-29
     next: PR text (Codex), commit locally, ask before push -->
# Plan: public project routes show active projects only (#268)
## Tasks
- [x] Store: ProjectAsync and ProjectsAsync return active only; handler: status=all gives 400
- [x] Content: keyed internal feed (list and by slug, all statuses) under /internal/v1, not gateway-routed, not in OpenAPI
- [x] Sponsorship ProjectCatalogue uses the internal feed with Internal:Key
- [x] Tests (every status, cache, restored draft, generic types, feed key rules, Sponsorship client, real client over real Content, gateway), docs, openapi.v1.yaml
- [x] Full suite on Postgres (6 known failures, none in touched classes), format, 23 mutations all killed, independent review (fixes applied)
- [x] Live proof on the real stack (Internal__Key on all services) and frontend check
- [ ] PR text (Codex), commit locally, ask before push
## Tests
- High blast radius (privacy, removes public reads, cross-service contract): dotnet test, format, mutations, live.
## Files
- ContentService/{Program.cs,ContentHttp.cs,InternalProjectEndpoints.cs,Data/ContentStore.cs}, SponsorshipService/Students/ProjectCatalogue.cs, BuildingBlocks/Aggregates/AggregateFeed.cs, tests/IntegrationTests (3 test files, 2 helpers), openapi.v1.yaml, docs/{CONTENT_CONTRACT,SPONSORSHIP,REPORTING_WAREHOUSE}.md
