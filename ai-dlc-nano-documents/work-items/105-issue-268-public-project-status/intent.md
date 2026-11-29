# Public projects: unpublished projects are readable by slug (#268)
- Source: issue #268 (DevCastBD/KJWebsite.Backend), labels bug, security, priority high
- Type: bug (privacy)
## Request
- GET /api/v1/content/projects/{slug} is anonymous and cached but returns draft, in_review, scheduled and archived projects.
- The public list offers status=all, which also exposes every status to anonymous callers.
- Since #244 a restored project comes back as a draft, so it is readable by slug too.
## Decisions
- Public project routes show active projects only; status=all on the public list becomes 400 (the cache is not caller-aware, so restricting it is unsafe) -> plan approved by user 2026-11-29
- SponsorshipService uses status=all and the by-slug route (ProjectCatalogue) to name and validate programmes -> user chose: add a keyed, non-gateway Content feed (Internal:Key, like /internal/v1/aggregates) and switch Sponsorship to it
## Out of scope
- Admin endpoints, news, generic types (confirmed by tests only), cache policy, #269 to #271, frontend.
## Follow-ups
- openapi.v1.yaml lists only 200 for project and news POSTs (already in backlog).
- Deploy: Content and Sponsorship must share Internal:Key (no appsettings sets it); without it Sponsorship reads 503 PROJECTS_UNAVAILABLE.
- Sponsorship ProjectCatalogue asks for limit=100, so programme names are cut past 100 projects.
- The internal feed applies the public translation fallback policy (a bn-only project can read as missing if en fallback is hidden).
- Frontend mock (src/mocks/handlers/content.ts) and its openapi copy still document status=all.
- The gateway forwards encoded dot-segment paths under /api/v1/content/ to Content; Content never routes them to the feed (tested, live-checked).
