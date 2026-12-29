# "MyHub news" — the announcements popup

Design reference for KAN-55 (backend) and KAN-56 (frontend). The tickets carry the buildable spec; this
is the reasoning behind it, committed here so it travels with the code rather than living in a comment.

## Decisions taken

**Audience is Admin accounts only in v1.** "MyHub news" is the vendor talking to the instance owner —
platform release notes and maintenance windows — not the creator talking to their viewers. The
`Audience` column still exists so that the latter becomes possible without a migration.

**Instance-local, no central feed.** No call-home, no hosted feed endpoint, no availability story to own.

**Two writers into one table:** a startup seeder for release notes shipped in the image, and admin CRUD
for maintenance warnings and anything ad-hoc.

## Why release notes ship in the image

This reverses an earlier argument. The first draft of this design said announcements are data and never
deploy artefacts, on the KAN-9 grounds that a merge proves a commit exists on a branch, not that it is
running — so a merge-triggered popup could announce features that are not live.

That holds for creator-to-viewer announcements. It **inverts** for vendor-to-admin release notes, because
there the deploy *is* the event being announced:

- Seeding at startup means the row appears exactly when the new build boots and its migration applies.
  That is deploy state, not git state — precisely what KAN-9 asks for.
- The alternative, CI POSTing to each instance's admin API, needs a scoped credential per tenant in CI.
  That is the same secrets-per-tenant problem `CF_DNS_API_TOKEN` exposed on 2026-08-06, and it scales
  badly.
- Shipping in the image needs no token, no network call, no CI plumbing, and behaves identically on
  instance 1 and instance 50.

What **cannot** be image-shipped is the advance maintenance warning, which must appear days before the
new image exists. That stays manual admin CRUD — a handful of rows a year, authored by the person
scheduling the window.

**Permanent constraint: copy is never auto-generated from PR titles.**

## Why dismissal is keyed on `Announcement.Id`

Not on a version string. Editing copy on an existing row must not re-nag; a genuinely new message is a
new row.

## Why seeder idempotency is keyed on `AnnouncementSeedLog`

Not on the `Announcements` table. If it checked `Announcements`, an admin deleting a seeded row would
have it resurrected on the next container restart, forever. The seed log records that a slug was once
seeded, independently of whether its row still exists.

## Enum wire format

There is **no** global `JsonStringEnumConverter` registered in `AddControllers()`. What exists is
per-enum converters — `StrictAccessStateConverter` on `AccessState`, and a type-level attribute on
`CoolingOffMode`. The four announcement enums follow that local per-enum pattern.

The API returns enum **names** regardless, and the SPA compares against names, never ordinals. KAN-43
shipped a completely dead admin toggle across exactly this mismatch, and it failed silently — the
control rendered, it just never matched. `SettingsEnumWireFormatTests` fails if anyone makes the
converter global, because two live things depend on ordinals staying the default: the ClientApp switches
over the bare ordinals of `StripeConnectAccountStatus`, and `options.Converters` outranks a type-level
`[JsonConverter]`, so a global converter would silently supersede `StrictAccessStateConverter`.

## Operating workflow this enables

1. **T-3 days, maintenance warning:** admin panel, `Kind=Maintenance`, `PublishFromUtc=now`,
   `WindowStart/EndUtc` = the planned UTC slot. If the deploy slips, edit one row.
2. **Author the release note** as `.changes/<slug>.md` in the PR being promoted.
3. **Deploy.** The seeder inserts it at startup; the popup appears for admins the moment the new build is
   actually serving.
4. The frontend renders maintenance windows in the viewer's **local** timezone from the stored UTC, so
   the admin authors one UTC window and nobody does timezone arithmetic by hand.

## The gap this closed (KAN-59)

The navbar bell is specified to list every announcement the reader was ever sent *including ones already
dismissed* — dismissal hides the popup, it must never destroy access to the information.

`GET /api/announcements/active` subtracts the caller's dismissals server-side, so as first shipped the
bell could only show dismissed rows for the **current page load**; after a reload it was never sent them.
Worse, `/active` also filters on `ExpiresUtc`, so a notice became permanently unreachable the moment it
lapsed. Caching announcement bodies client-side in `localStorage` was considered and rejected: it would
keep showing notices that have since expired or been deleted by the admin, which is worse than showing
fewer.

KAN-59 closes this with a **separate endpoint**, `GET /api/announcements/history`, rather than the
`includeDismissed=true` flag on `/active` this document originally proposed. The two questions turned out
to be different questions, not one question with a switch:

| | `/active` | `/history` |
|---|---|---|
| answers | "should this pop up?" | "what have I been sent?" |
| expiry | filtered out | **irrelevant** — the point of the endpoint |
| dismissed rows | removed | kept, with `dismissedAtUtc` |
| order | Severity DESC, PublishFrom DESC | PublishFrom DESC, Id DESC |
| shape | bare array, `private, max-age=60` | `{items, nextCursor}`, **uncached** |

Overloading `/active` with a flag would have made one route return two orderings and two cache policies
off a query parameter, and every future reader of it would have to work out which mode the popup relies
on. `/active` is therefore untouched — the popup and the unread badge both still read it, and the badge
rule stays "undismissed AND active" so an expired notice nobody opened does not nag forever.

Paging is keyset (`cursor` = the last seen `(PublishFromUtc, Id)` pair, base64url), `take` default 50 and
clamped at 100. That is precaution, not need: an instance publishes a handful of announcements a year.

Audience is evaluated at **read** time, so an account promoted to admin retroactively sees `AdminOnly`
history. Deliberate: announcements are instance-wide broadcasts, not per-user deliveries, and modelling
"was this person eligible when it was published" needs a delivery table nobody has asked for.
