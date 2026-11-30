<!-- phase: WRAP-UP | branch: Feature/issue-269-generic-slug-race-409 | tasks: 6/7
     base: 9fbb8fc | updated: 2026-11-29
     next: PR text (Codex), commit locally, ask before push -->
# Plan: lost slug races answer 409 on generic create, rename and tag create (#269)
## Tasks
- [x] GenericContentStore.SaveAsync returns a refusal for a lost create race (SlugConflict), call sites updated
- [x] RenameAsync: catch DbUpdateException, roll back, re-check the new slug, 409 SLUG_TAKEN with the shared rename text
- [x] TaxonomyStore.SaveNamesAsync (create): slug race SLUG_TAKEN, name race TAG_NAME_TAKEN, other errors rethrown
- [x] Tests: interceptor tests (SQLite + Postgres twins) for create (8 types), rename, tag slug, tag name; propagation of other DB errors; parallel smoke
- [x] Full suite on Postgres, format, exporter verify, mutations, independent review
- [x] Live proof on the real stack (parallel creates, renames, tags)
- [ ] PR text (Codex), commit locally, ask before push
## Tests
- High blast radius (concurrency, write paths): dotnet test, format, mutations, live.
## Files
- ContentService/Data/{GenericContentStore.cs,TaxonomyStore.cs,ContentStore.cs (shared helper)}, tests/IntegrationTests (slug race tests)
