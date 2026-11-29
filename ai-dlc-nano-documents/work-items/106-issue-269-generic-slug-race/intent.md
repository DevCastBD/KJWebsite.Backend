# Generic content: concurrent slug creates and renames must return 409 instead of 500 (#269)
- Source: issue #269 (DevCastBD/KJWebsite.Backend), labels bug, backend, area:content, priority:medium
- Type: bug (concurrency)
## Request
- A lost create race on a generic content type answers 500 (unique (Type, Slug) index, DbUpdateException unhandled in GenericContentStore.SaveAsync).
- RenameAsync has the same gap between its AnyAsync check and the save, inside an explicit transaction.
- Tag create (TaxonomyStore) has the same pattern on the slug and on the (Lang, NormalizedName) index.
## Decisions
- Rename race answers the same text as the rename pre-check (message extracted to one shared helper); create races use SlugConflict (user confirmed 2026-11-30)
- Tags: fix slug race (SLUG_TAKEN) and name race (TAG_NAME_TAKEN) on create; tag replace left as is, noted as follow-up (user confirmed 2026-11-30)
- PostgreSQL aborts a transaction after a failed statement: the rename lookup runs after rolling back; only the Postgres twin test proves it
## Out of scope
- Projects and news (done in #267), pre-check logic, existing status codes and texts, tag replace.
## Follow-ups
- Tag replace (PUT) name race still answers 500.
- Concurrent renames of ONE item to DIFFERENT slugs hit the redirect FromPath unique index and answer 500 (a stale-edit CONFLICT would fit).
- SlugDeletedAsync is duplicated in ContentStore and GenericContentStore; FailingUpdateInterceptor is now also used for inserts (naming).
