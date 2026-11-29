# Projects and news: POST must refuse an existing slug (#244)
- Source: issue #244 https://github.com/DevCastBD/KJWebsite.Backend/issues/244 (follow-up of #242, PR #243)
- Type: bug (inconsistency), small
## Request
- `POST /api/v1/admin/content/projects` and `/news` still overwrite or revive an existing slug and answer 201 (with a null body on a conflict). Align them with the generic content types: 409 `SLUG_TAKEN`, nothing changed.
## Decisions
- Mirror `GenericContentStore` exactly: an existing slug, live or deleted, is a 409 `SLUG_TAKEN` with the same two messages (use PUT for a live item; restore a deleted one from the trash) → plan approved by the user.
- The only callers of the store methods are the four handlers, so the store itself changes (`mustExist` false means create only).
- A create that loses a race on the unique (Type, Slug) index is also SLUG_TAKEN (the loser used to get a 500).
## Out of scope
- #245, #241, the findings from the FE#388 live runs, any frontend change for the 409.
## Follow-ups
- Public project-by-slug endpoint returns draft, in_review and archived projects to anonymous callers (ProjectAsync has no status filter; news and the list do): proposed as its own issue.
- GenericContentStore has the same unhandled create race (and RenameAsync between its check and the save): the loser answers 500.
- openapi.v1.yaml lists only 200 for both POSTs (no Produces metadata); the real answers are 201, 400, 403, 409.
- Restoring now needs content.update (the restore route), where reviving by POST needed content.create; same as the generic types.
- How the frontend content editor words a 409 on create was not observed.
