<!-- phase: WRAP-UP | branch: Feature/issue-244-projects-news-slug-conflict | tasks: 5/6
     base: b934167 | updated: 2026-11-29
     next: second full suite, dotnet format on the changed files, commit locally, PR text via Codex, ask before push -->
# Plan: POST on projects and news refuses an existing slug (#244)
## Tasks
- [x] Store: UpsertProjectAsync and UpsertNewsAsync return Conflict + SLUG_TAKEN for an existing slug when not updating (shared SlugConflict wording, create race too)
- [x] Handlers: 201 only for a created item, Failure(...) otherwise; summaries and descriptions
- [x] Restore route works for project and news (message points to the trash)
- [x] Tests: ContentPersistenceTests changed on purpose; ContentSlugConflictTests (deterministic race on SQLite and Postgres, no-save guard, update-failure guard); docs and openapi.v1.yaml
- [x] 15 mutations all killed; independent review (docs and race test fixed); live proof on the real services incl. 16 of 16 parallel creates
- [ ] Second full suite, commit locally, PR text (Codex), ask before push
## Tests
- Standard, high care (changes what a write does to existing content): dotnet test, dotnet format, mutations, live.
## Files
- src/Services/ContentService/{Program.cs,GenericContentEndpoints.cs,Data/ContentStore.cs,Data/GenericContentStore.cs}, tests/IntegrationTests/.../{ContentPersistenceTests,ContentSlugConflictTests}.cs, openapi.v1.yaml, docs/{CONTENT_CONTRACT,CONTENT_MODEL}.md
