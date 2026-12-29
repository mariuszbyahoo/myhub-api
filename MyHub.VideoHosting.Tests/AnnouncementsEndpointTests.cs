using MyHub.VideoHosting.API.Controllers;
using MyHub.VideoHosting.Contracts.Services;
using MyHub.VideoHosting.DTOs.Announcements;
using MyHub.VideoHosting.DTOs.Localization;
using MyHub.VideoHosting.DTOs.Settings;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Claims;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace MyHub.VideoHosting.Tests
{
    /// <summary>
    /// The announcement endpoints pinned at the REAL HTTP boundary — same shape as
    /// SettingsEnumWireFormatTests: self-hosts the two controllers over a stub service, so no Postgres and
    /// no Stripe.
    ///
    /// <para>
    /// It has to be this boundary, for the reason KAN-43 taught the hard way: the bug it exists to prevent
    /// lives entirely in the SERIALIZER. MyHubSettingsModel.CoolingOffMode was correct in C#, correct in
    /// storage, and green across the whole unit suite, while MVC put an ORDINAL on the wire and the SPA
    /// compared names — so GET /Settings reported a mode the panel could not match and PUT /Settings
    /// rejected the panel's own payload. Nothing below HTTP can observe that. The announcement contract
    /// carries FOUR enums into the same trap, and the frontend half of this feature (part 2/2) is written
    /// against names.
    /// </para>
    /// <para>
    /// The host below calls a bare <c>services.AddControllers()</c> — deliberately identical to Program.cs
    /// — so these tests exercise the production JSON configuration rather than one invented for the test.
    /// </para>
    /// </summary>
    public class AnnouncementsEndpointTests
    {
        private const string ActiveRoute = "/api/announcements/active";
        private const string HistoryRoute = "/api/announcements/history";
        private const string AdminRoute = "/api/admin/announcements";

        // ── the wire format: names, not ordinals ─────────────────────────────────────

        [Fact]
        public async Task Active_emits_kind_and_severity_as_names()
        {
            var (server, client, stub) = Host();
            using (server)
            {
                stub.Active.Add(new ActiveAnnouncementDto
                {
                    Id = Guid.NewGuid(),
                    Title = "Planned downtime",
                    BodyMarkdown = "Sunday.",
                    Kind = AnnouncementKind.Maintenance,
                    Severity = AnnouncementSeverity.Warning,
                    PublishFromUtc = DateTime.UtcNow
                });

                var body = await client.GetStringAsync(ActiveRoute);
                var announcement = JsonDocument.Parse(body).RootElement[0];

                // A NUMBER on either of these is the KAN-43 regression, in a new place.
                Assert.Equal(JsonValueKind.String, announcement.GetProperty("kind").ValueKind);
                Assert.Equal("Maintenance", announcement.GetProperty("kind").GetString());
                Assert.Equal(JsonValueKind.String, announcement.GetProperty("severity").ValueKind);
                Assert.Equal("Warning", announcement.GetProperty("severity").GetString());
            }
        }

        [Theory]
        [InlineData(AnnouncementKind.Release, "Release")]
        [InlineData(AnnouncementKind.Maintenance, "Maintenance")]
        public async Task Every_kind_reads_back_as_its_exact_name(AnnouncementKind kind, string wire)
        {
            var (server, client, stub) = Host();
            using (server)
            {
                stub.Active.Add(new ActiveAnnouncementDto { Id = Guid.NewGuid(), Kind = kind, Title = "t", BodyMarkdown = "b" });

                var json = JsonDocument.Parse(await client.GetStringAsync(ActiveRoute)).RootElement[0];

                Assert.Equal(wire, json.GetProperty("kind").GetString());
            }
        }

        [Theory]
        [InlineData(AnnouncementSeverity.Info, "Info")]
        [InlineData(AnnouncementSeverity.Warning, "Warning")]
        public async Task Every_severity_reads_back_as_its_exact_name(AnnouncementSeverity severity, string wire)
        {
            var (server, client, stub) = Host();
            using (server)
            {
                stub.Active.Add(new ActiveAnnouncementDto { Id = Guid.NewGuid(), Severity = severity, Title = "t", BodyMarkdown = "b" });

                var json = JsonDocument.Parse(await client.GetStringAsync(ActiveRoute)).RootElement[0];

                Assert.Equal(wire, json.GetProperty("severity").GetString());
            }
        }

        [Theory]
        [InlineData(AnnouncementAudience.Everyone, "Everyone")]
        [InlineData(AnnouncementAudience.Subscribers, "Subscribers")]
        [InlineData(AnnouncementAudience.AdminOnly, "AdminOnly")]
        public async Task Every_audience_reads_back_as_its_exact_name_on_the_admin_list(AnnouncementAudience audience, string wire)
        {
            // The admin panel's audience selector matches on these literals, so a rename or a re-casing
            // silently turns the control into a lie — exactly the KAN-43 failure mode.
            var (server, client, stub) = Host();
            using (server)
            {
                stub.All.Add(new AnnouncementDto { Id = Guid.NewGuid(), Audience = audience, Title = Both("t"), BodyMarkdown = Both("b") });

                var json = JsonDocument.Parse(await client.GetStringAsync(AdminRoute)).RootElement[0];

                Assert.Equal(wire, json.GetProperty("audience").GetString());
            }
        }

        [Theory]
        [InlineData(AnnouncementSource.Seeded, "Seeded")]
        [InlineData(AnnouncementSource.Admin, "Admin")]
        public async Task Source_crosses_the_wire_as_a_name(AnnouncementSource source, string wire)
        {
            // The panel decides whether to disable the slug field from this value; an ordinal here would
            // make it disable the field on the wrong rows.
            var (server, client, stub) = Host();
            using (server)
            {
                stub.All.Add(new AnnouncementDto { Id = Guid.NewGuid(), Source = source, Title = Both("t"), BodyMarkdown = Both("b") });

                var json = JsonDocument.Parse(await client.GetStringAsync(AdminRoute)).RootElement[0];

                Assert.Equal(wire, json.GetProperty("source").GetString());
            }
        }

        [Fact]
        public async Task Post_accepts_every_enum_as_a_name()
        {
            // Verbatim the payload an admin panel form would send.
            var (server, client, stub) = Host();
            using (server)
            {
                var res = await Post(client, """
                    {"slug":"2026-09-maintenance","kind":"Maintenance","audience":"Everyone","severity":"Warning",
                     "title":{"en":"Scheduled maintenance","pl":"Planowana przerwa techniczna"},
                     "bodyMarkdown":{"en":"Sunday 02:00-04:00 UTC.","pl":"Niedziela 02:00-04:00 UTC."}}
                    """);

                Assert.Equal(HttpStatusCode.Created, res.status);
                Assert.Equal(AnnouncementKind.Maintenance, stub.Created!.Kind);
                Assert.Equal(AnnouncementAudience.Everyone, stub.Created.Audience);
                Assert.Equal(AnnouncementSeverity.Warning, stub.Created.Severity);
                // The echoed row is what the panel puts straight back into its state, so it must speak the
                // same language it just sent.
                Assert.Equal("Maintenance", JsonDocument.Parse(res.body).RootElement.GetProperty("kind").GetString());
            }
        }

        [Fact]
        public async Task Post_still_accepts_a_legacy_ordinal()
        {
            // allowIntegerValues stays at its default, matching CoolingOffMode rather than introducing a
            // second, stricter house rule for a contract nothing depends on yet.
            var (server, client, stub) = Host();
            using (server)
            {
                var res = await Post(client, """{"kind":1,"audience":0,"severity":1,"title":{"en":"t","pl":"t"},"bodyMarkdown":{"en":"b","pl":"b"}}""");

                Assert.Equal(HttpStatusCode.Created, res.status);
                Assert.Equal(AnnouncementKind.Maintenance, stub.Created!.Kind);
                Assert.Equal(AnnouncementAudience.Everyone, stub.Created.Audience);
            }
        }

        [Fact]
        public async Task Post_rejects_a_name_that_is_not_a_member()
        {
            var (server, client, stub) = Host();
            using (server)
            {
                var res = await Post(client, """{"audience":"Anybody","title":{"en":"t","pl":"t"},"bodyMarkdown":{"en":"b","pl":"b"}}""");

                Assert.Equal(HttpStatusCode.BadRequest, res.status);
                Assert.Null(stub.Created); // and nothing was written on the way to the 400
            }
        }

        [Fact]
        public async Task An_omitted_audience_defaults_to_the_narrowest_one()
        {
            var (server, client, stub) = Host();
            using (server)
            {
                var res = await Post(client, Complete);

                Assert.Equal(HttpStatusCode.Created, res.status);
                // A forgotten key must never widen distribution past the instance owner.
                Assert.Equal(AnnouncementAudience.AdminOnly, stub.Created!.Audience);
            }
        }

        // ── the reader route ─────────────────────────────────────────────────────────

        [Fact]
        public async Task Active_is_cached_PRIVATELY_for_60_seconds()
        {
            var (server, client, _) = Host();
            using (server)
            {
                var res = await client.GetAsync(ActiveRoute);

                var cacheControl = res.Headers.CacheControl;
                Assert.NotNull(cacheControl);
                Assert.Equal(TimeSpan.FromSeconds(60), cacheControl!.MaxAge);
                // `private` is not decoration: the payload is filtered per caller by audience AND by their
                // own dismissals, so a shared/proxy cache on this hop would hand one user's announcements
                // — possibly an AdminOnly one — to the next user through it.
                Assert.True(cacheControl.Private);
                Assert.False(cacheControl.Public);
            }
        }

        [Fact]
        public async Task Active_returns_an_empty_array_when_there_is_nothing_to_say()
        {
            // The normal case on a healthy instance, and the popup must not treat it as an error.
            var (server, client, _) = Host();
            using (server)
            {
                var res = await client.GetAsync(ActiveRoute);

                Assert.Equal(HttpStatusCode.OK, res.StatusCode);
                Assert.Equal("[]", (await res.Content.ReadAsStringAsync()).Trim());
            }
        }

        [Fact]
        public async Task Active_never_leaks_the_internal_user_id_or_the_provenance()
        {
            // The route projects ActiveAnnouncementDto, not the full row. An allow-list, so a column added
            // to the entity later cannot reach a reader just by existing.
            var (server, client, stub) = Host();
            using (server)
            {
                stub.Active.Add(new ActiveAnnouncementDto { Id = Guid.NewGuid(), Title = "t", BodyMarkdown = "b" });

                var json = JsonDocument.Parse(await client.GetStringAsync(ActiveRoute)).RootElement[0];

                Assert.False(json.TryGetProperty("createdByUserId", out _));
                Assert.False(json.TryGetProperty("source", out _));
            }
        }

        [Fact]
        public async Task Active_requires_authentication()
        {
            var (server, client, _) = Host(authenticated: false);
            using (server)
            {
                Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(ActiveRoute)).StatusCode);
            }
        }

        [Fact]
        public async Task Dismiss_answers_204_and_404_but_never_409()
        {
            var (server, client, stub) = Host();
            using (server)
            {
                var known = Guid.NewGuid();
                stub.Dismissable.Add(known);

                var first = await client.PostAsync($"/api/announcements/{known}/dismiss", null);
                // The repeat is the double-fired close button: still a 204.
                var second = await client.PostAsync($"/api/announcements/{known}/dismiss", null);
                var unknown = await client.PostAsync($"/api/announcements/{Guid.NewGuid()}/dismiss", null);

                Assert.Equal(HttpStatusCode.NoContent, first.StatusCode);
                Assert.Equal(HttpStatusCode.NoContent, second.StatusCode);
                // Missing OR out-of-audience — indistinguishable, so an id cannot be probed for existence.
                Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
            }
        }

        // ── the history route ────────────────────────────────────────────────────────

        [Fact]
        public async Task History_is_NOT_cached()
        {
            // Unlike /active's 60 s. DismissedAtUtc flips the instant the user closes a popup, and a
            // cached history would then show a row they just dismissed as still unread. /active can
            // tolerate a minute of staleness precisely because it is only ever additive.
            var (server, client, _) = Host();
            using (server)
            {
                var res = await client.GetAsync(HistoryRoute);

                Assert.Equal(HttpStatusCode.OK, res.StatusCode);
                Assert.Null(res.Headers.CacheControl);
            }
        }

        [Fact]
        public async Task History_is_an_object_with_items_and_a_next_cursor()
        {
            var (server, client, stub) = Host();
            using (server)
            {
                stub.History.Items = new[]
                {
                    new AnnouncementHistoryItemDto
                    {
                        Id = Guid.NewGuid(),
                        Title = "Planned downtime",
                        BodyMarkdown = "Sunday.",
                        Kind = AnnouncementKind.Maintenance,
                        Severity = AnnouncementSeverity.Warning,
                        PublishFromUtc = DateTime.UtcNow.AddDays(-2),
                        ExpiresUtc = DateTime.UtcNow.AddDays(-1),
                        DismissedAtUtc = DateTime.UtcNow.AddDays(-2)
                    }
                };
                stub.History.NextCursor = "opaque-cursor";

                var json = JsonDocument.Parse(await client.GetStringAsync(HistoryRoute)).RootElement;
                var item = json.GetProperty("items")[0];

                Assert.Equal("opaque-cursor", json.GetProperty("nextCursor").GetString());
                // The same KAN-43 trap as /active, in a new place: the SPA compares names.
                Assert.Equal("Maintenance", item.GetProperty("kind").GetString());
                Assert.Equal("Warning", item.GetProperty("severity").GetString());
                // The field that makes this list worth having — the popup's payload has no such thing.
                Assert.Equal(JsonValueKind.String, item.GetProperty("dismissedAtUtc").ValueKind);
                Assert.Equal(JsonValueKind.String, item.GetProperty("expiresUtc").ValueKind);
            }
        }

        [Fact]
        public async Task History_never_leaks_the_internal_user_id_or_the_provenance()
        {
            // Same allow-list discipline as /active: history is a READER surface, not the admin list.
            var (server, client, stub) = Host();
            using (server)
            {
                stub.History.Items = new[] { new AnnouncementHistoryItemDto { Id = Guid.NewGuid(), Title = "t", BodyMarkdown = "b" } };

                var item = JsonDocument.Parse(await client.GetStringAsync(HistoryRoute)).RootElement
                    .GetProperty("items")[0];

                Assert.False(item.TryGetProperty("createdByUserId", out _));
                Assert.False(item.TryGetProperty("source", out _));
            }
        }

        [Fact]
        public async Task History_passes_take_and_cursor_through_untouched()
        {
            var (server, client, stub) = Host();
            using (server)
            {
                await client.GetAsync($"{HistoryRoute}?take=7&cursor={AnnouncementHistoryCursor.Encode(DateTime.UtcNow, Guid.NewGuid())}");

                // Clamping is the SERVICE's rule (asserted against the real one in AnnouncementServiceTests);
                // the controller must not quietly pre-empt it with a second, divergent one.
                Assert.Equal(7, stub.RequestedTake);
                Assert.NotNull(stub.RequestedCursor);
            }
        }

        [Fact]
        public async Task A_malformed_cursor_is_a_400_rather_than_a_silent_rewind()
        {
            // Serving page one for an unreadable cursor looks to a paging client exactly like an endless
            // list: it would loop over the first page forever.
            var (server, client, stub) = Host();
            using (server)
            {
                var res = await client.GetAsync($"{HistoryRoute}?cursor=%2Fnot-a-cursor%3D");

                Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
                Assert.Equal("invalid-cursor",
                    JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement.GetProperty("code").GetString());
                // …and the service was never consulted on the way to the refusal.
                Assert.False(stub.HistoryRequested);
            }
        }

        [Fact]
        public async Task History_requires_authentication()
        {
            var (server, client, _) = Host(authenticated: false);
            using (server)
            {
                Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(HistoryRoute)).StatusCode);
            }
        }

        [Fact]
        public async Task History_is_open_to_a_non_admin()
        {
            // It is a READER route. The audience filter inside the service is what narrows it, not a role
            // check on the controller — an ordinary viewer has a history too.
            var (server, client, _) = Host(asAdmin: false);
            using (server)
            {
                Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(HistoryRoute)).StatusCode);
            }
        }

        // ── the admin routes ─────────────────────────────────────────────────────────

        [Fact]
        public async Task The_admin_routes_refuse_a_non_admin()
        {
            var (server, client, _) = Host(asAdmin: false);
            using (server)
            {
                Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(AdminRoute)).StatusCode);
                Assert.Equal(HttpStatusCode.Forbidden, (await Post(client, Complete)).status);
                Assert.Equal(HttpStatusCode.Forbidden,
                    (await client.DeleteAsync($"{AdminRoute}/{Guid.NewGuid()}")).StatusCode);
            }
        }

        [Fact]
        public async Task Post_stamps_the_calling_admin_rather_than_trusting_the_body()
        {
            var (server, client, stub) = Host();
            using (server)
            {
                await Post(client, """{"title":{"en":"t","pl":"t"},"bodyMarkdown":{"en":"b","pl":"b"},"createdByUserId":"somebody-else","source":"Seeded"}""");

                Assert.Equal(TestAnnouncementsAuthHandler.UserId, stub.CreatedBy);
            }
        }

        [Theory]
        [InlineData("""{"bodyMarkdown":{"en":"b","pl":"b"}}""", "title-required")]
        // Every language blank still reads as "you wrote no title", NOT as an incomplete translation —
        // there is nothing partial about it, and the panel already renders this code on the title field.
        [InlineData("""{"title":{"en":"   ","pl":""},"bodyMarkdown":{"en":"b","pl":"b"}}""", "title-required")]
        // …and a title map that is present but entirely EMPTY is the same refusal, not a 500.
        [InlineData("""{"title":{},"bodyMarkdown":{"en":"b","pl":"b"}}""", "title-required")]
        [InlineData("""{"title":{"en":"t","pl":"t"}}""", "body-markdown-required")]
        [InlineData("""{"title":{"en":"t","pl":"t"},"bodyMarkdown":{"en":"b","pl":"b"},"publishFromUtc":"2026-09-02T00:00:00Z","expiresUtc":"2026-09-01T00:00:00Z"}""", "expires-before-publish")]
        [InlineData("""{"title":{"en":"t","pl":"t"},"bodyMarkdown":{"en":"b","pl":"b"},"windowStartUtc":"2026-09-02T00:00:00Z","windowEndUtc":"2026-09-01T00:00:00Z"}""", "window-ends-before-it-starts")]
        public async Task Post_refuses_a_bad_body_with_a_machine_readable_code(string payload, string code)
        {
            // Codes, not ProblemDetails: the panel switches on them, the same convention as
            // AdminModerationController.
            var (server, client, stub) = Host();
            using (server)
            {
                var res = await Post(client, payload);

                Assert.Equal(HttpStatusCode.BadRequest, res.status);
                Assert.Equal(code, JsonDocument.Parse(res.body).RootElement.GetProperty("code").GetString());
                Assert.Null(stub.Created);
            }
        }

        [Fact]
        public async Task A_title_longer_than_the_cap_is_refused_in_ANY_language()
        {
            // The cap is per language, so an over-long POLISH title is refused even though the English one
            // is fine. A combined budget would make one translation shorten another.
            var (server, client, _) = Host();
            using (server)
            {
                var res = await Post(client,
                    $"{{\"title\":{{\"en\":\"t\",\"pl\":\"{new string('x', 201)}\"}},\"bodyMarkdown\":{{\"en\":\"b\",\"pl\":\"b\"}}}}");

                Assert.Equal(HttpStatusCode.BadRequest, res.status);
                Assert.Equal("title-too-long", JsonDocument.Parse(res.body).RootElement.GetProperty("code").GetString());
            }
        }

        [Fact]
        public async Task Put_surfaces_the_slug_rules_as_409s()
        {
            var (server, client, stub) = Host();
            using (server)
            {
                var id = Guid.NewGuid();

                stub.UpdateOutcome = AnnouncementWriteOutcome.SlugImmutable;
                var immutable = await Put(client, id, WithSlug("renamed"));
                stub.UpdateOutcome = AnnouncementWriteOutcome.SlugTaken;
                var taken = await Put(client, id, WithSlug("taken"));
                stub.UpdateOutcome = AnnouncementWriteOutcome.NotFound;
                var missing = await Put(client, id, Complete);

                Assert.Equal(HttpStatusCode.Conflict, immutable.status);
                Assert.Equal("slug-immutable", JsonDocument.Parse(immutable.body).RootElement.GetProperty("code").GetString());
                Assert.Equal(HttpStatusCode.Conflict, taken.status);
                Assert.Equal("slug-taken", JsonDocument.Parse(taken.body).RootElement.GetProperty("code").GetString());
                Assert.Equal(HttpStatusCode.NotFound, missing.status);
            }
        }

        [Fact]
        public async Task Delete_answers_204_then_404()
        {
            var (server, client, stub) = Host();
            using (server)
            {
                var id = Guid.NewGuid();
                stub.Deletable.Add(id);

                Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"{AdminRoute}/{id}")).StatusCode);
                Assert.Equal(HttpStatusCode.NotFound,
                    (await client.DeleteAsync($"{AdminRoute}/{Guid.NewGuid()}")).StatusCode);
            }
        }

        // ── bilingual: the wire shape of the two halves ──────────────────────────────

        [Fact]
        public async Task Active_puts_PLAIN_STRINGS_on_the_wire_never_the_dictionary()
        {
            // The whole point of resolving server-side. A popup that received
            // {"title":{"en":…,"pl":…}} would have to learn the shape, pick a language, and re-implement
            // the fallback rule — three chances to disagree with the server.
            var (server, client, stub) = Host();
            using (server)
            {
                stub.Active.Add(new ActiveAnnouncementDto
                {
                    Id = Guid.NewGuid(),
                    Title = "Planowana przerwa",
                    BodyMarkdown = "Niedziela."
                });

                var json = JsonDocument.Parse(await client.GetStringAsync($"{ActiveRoute}?lang=pl")).RootElement[0];

                Assert.Equal(JsonValueKind.String, json.GetProperty("title").ValueKind);
                Assert.Equal(JsonValueKind.String, json.GetProperty("bodyMarkdown").ValueKind);
                Assert.Equal("Planowana przerwa", json.GetProperty("title").GetString());
            }
        }

        [Fact]
        public async Task History_puts_PLAIN_STRINGS_on_the_wire_too()
        {
            var (server, client, stub) = Host();
            using (server)
            {
                stub.History.Items = new[]
                {
                    new AnnouncementHistoryItemDto { Id = Guid.NewGuid(), Title = "Tytuł", BodyMarkdown = "Treść." }
                };

                var item = JsonDocument.Parse(await client.GetStringAsync($"{HistoryRoute}?lang=pl")).RootElement
                    .GetProperty("items")[0];

                Assert.Equal(JsonValueKind.String, item.GetProperty("title").ValueKind);
                Assert.Equal(JsonValueKind.String, item.GetProperty("bodyMarkdown").ValueKind);
            }
        }

        [Theory]
        [InlineData("pl")]
        [InlineData("en")]
        public async Task Both_reader_routes_forward_the_requested_language(string lang)
        {
            var (server, client, stub) = Host();
            using (server)
            {
                await client.GetAsync($"{ActiveRoute}?lang={lang}");
                Assert.Equal(lang, stub.RequestedLanguage);

                await client.GetAsync($"{HistoryRoute}?lang={lang}");
                Assert.Equal(lang, stub.RequestedLanguage);
            }
        }

        [Fact]
        public async Task An_absent_or_nonsense_lang_is_forwarded_unchanged_and_never_a_400()
        {
            // The controller does NOT pre-validate: falling back is the service's rule (one place), and a
            // reader's popup must not break over a query-string typo.
            var (server, client, stub) = Host();
            using (server)
            {
                Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(ActiveRoute)).StatusCode);
                Assert.Null(stub.RequestedLanguage);

                Assert.Equal(HttpStatusCode.OK, (await client.GetAsync($"{ActiveRoute}?lang=klingon")).StatusCode);
                Assert.Equal("klingon", stub.RequestedLanguage);
            }
        }

        [Fact]
        public async Task The_admin_list_returns_the_WHOLE_dictionary()
        {
            // The mirror image of /active: the editor has to show and write every language at once, so
            // resolving one here would make the second language uneditable.
            var (server, client, stub) = Host();
            using (server)
            {
                stub.All.Add(new AnnouncementDto
                {
                    Id = Guid.NewGuid(),
                    Title = new LocalizedText { ["en"] = "Planned downtime", ["pl"] = "Planowana przerwa" },
                    BodyMarkdown = new LocalizedText { ["en"] = "Sunday.", ["pl"] = "Niedziela." }
                });

                var json = JsonDocument.Parse(await client.GetStringAsync(AdminRoute)).RootElement[0];
                var title = json.GetProperty("title");

                Assert.Equal(JsonValueKind.Object, title.ValueKind);
                Assert.Equal("Planned downtime", title.GetProperty("en").GetString());
                Assert.Equal("Planowana przerwa", title.GetProperty("pl").GetString());
                // The language codes are DATA, not C# property names — camelCasing them would rename "pl".
                Assert.Equal("Niedziela.", json.GetProperty("bodyMarkdown").GetProperty("pl").GetString());
            }
        }

        // ── bilingual: the completeness refusal ──────────────────────────────────────

        [Theory]
        [InlineData("""{"title":{"en":"t"},"bodyMarkdown":{"en":"b","pl":"b"}}""", "title", "pl")]
        [InlineData("""{"title":{"en":"t","pl":"t"},"bodyMarkdown":{"en":"b"}}""", "bodyMarkdown", "pl")]
        // A blank is an ABSENT translation, not a present one — otherwise "never invent a translation"
        // would be satisfiable with a space bar.
        [InlineData("""{"title":{"en":"t","pl":"   "},"bodyMarkdown":{"en":"b","pl":"b"}}""", "title", "pl")]
        public async Task A_missing_language_is_refused_and_the_payload_NAMES_the_pair(
            string payload, string field, string language)
        {
            var (server, client, stub) = Host();
            using (server)
            {
                var res = await Post(client, payload);

                Assert.Equal(HttpStatusCode.BadRequest, res.status);
                var body = JsonDocument.Parse(res.body).RootElement;
                Assert.Equal("announcement-translation-incomplete", body.GetProperty("code").GetString());

                // The payload the panel needs: WHICH box to put the error next to. A bare code would make
                // it render one generic message above a four-box form.
                var missing = body.GetProperty("missing");
                Assert.Equal(1, missing.GetArrayLength());
                Assert.Equal(field, missing[0].GetProperty("field").GetString());
                Assert.Equal(language, missing[0].GetProperty("language").GetString());

                // …and nothing was written on the way to the refusal.
                Assert.Null(stub.Created);
            }
        }

        [Fact]
        public async Task Every_missing_pair_is_reported_at_once()
        {
            // One round trip per missing translation would make the panel show errors one box at a time.
            var (server, client, _) = Host();
            using (server)
            {
                var res = await Post(client, """{"title":{"en":"t"},"bodyMarkdown":{"en":"b"}}""");

                var missing = JsonDocument.Parse(res.body).RootElement.GetProperty("missing");
                Assert.Equal(2, missing.GetArrayLength());
                Assert.Equal("title", missing[0].GetProperty("field").GetString());
                Assert.Equal("bodyMarkdown", missing[1].GetProperty("field").GetString());
            }
        }

        [Fact]
        public async Task A_complete_write_goes_through()
        {
            var (server, client, stub) = Host();
            using (server)
            {
                var res = await Post(client, Complete);

                Assert.Equal(HttpStatusCode.Created, res.status);
                Assert.Equal("t", stub.Created!.Title!["pl"]);
            }
        }

        [Fact]
        public async Task The_completeness_rule_follows_the_CONFIGURED_languages()
        {
            // Not a hardcoded en/pl pair: an instance that publishes only English must be able to save an
            // English-only announcement, and one that adds a third language must be held to it.
            var (english, client, _) = Host(languages: new[] { "en" });
            using (english)
            {
                Assert.Equal(HttpStatusCode.Created,
                    (await Post(client, """{"title":{"en":"t"},"bodyMarkdown":{"en":"b"}}""")).status);
            }

            var (trilingual, client3, _) = Host(languages: new[] { "en", "pl", "de" });
            using (trilingual)
            {
                var res = await Post(client3, Complete);

                Assert.Equal(HttpStatusCode.BadRequest, res.status);
                var missing = JsonDocument.Parse(res.body).RootElement.GetProperty("missing");
                Assert.Equal(2, missing.GetArrayLength());
                Assert.All(missing.EnumerateArray(), m => Assert.Equal("de", m.GetProperty("language").GetString()));
            }
        }

        [Fact]
        public async Task The_update_path_enforces_the_same_rule_as_create()
        {
            // An edit that drops a translation is the easy way to end up with a half-translated row, so PUT
            // cannot be the lenient one.
            var (server, client, _) = Host();
            using (server)
            {
                var res = await Put(client, Guid.NewGuid(), """{"title":{"en":"t"},"bodyMarkdown":{"en":"b","pl":"b"}}""");

                Assert.Equal(HttpStatusCode.BadRequest, res.status);
                Assert.Equal("announcement-translation-incomplete",
                    JsonDocument.Parse(res.body).RootElement.GetProperty("code").GetString());
            }
        }

        // ── host ─────────────────────────────────────────────────────────────────────

        /// <summary>A complete bilingual field — the shape every accepted admin write now has to carry.</summary>
        private static LocalizedText Both(string value) => new() { ["en"] = value, ["pl"] = value };

        /// <summary>The minimal payload that PASSES validation on this instance's two languages.</summary>
        private const string Complete =
            """{"title":{"en":"t","pl":"t"},"bodyMarkdown":{"en":"b","pl":"b"}}""";

        private static string WithSlug(string slug) =>
            $"{{\"title\":{{\"en\":\"t\",\"pl\":\"t\"}},\"bodyMarkdown\":{{\"en\":\"b\",\"pl\":\"b\"}},\"slug\":\"{slug}\"}}";

        private static (TestServer server, HttpClient client, StubAnnouncements stub) Host(
            bool asAdmin = true, bool authenticated = true, string[]? languages = null)
        {
            var stub = new StubAnnouncements();
            var builder = new WebHostBuilder()
                .ConfigureServices(services =>
                {
                    services.AddSpaOrigin();
                    services.AddControllers()
                        .AddApplicationPart(typeof(AnnouncementsController).Assembly);
                    services.AddSingleton<IAnnouncementService>(stub);
                    // The admin controller reads the configured language list to decide what "complete"
                    // means. A stub rather than the real SettingsService: this suite has no Postgres, and
                    // the settings RULES are asserted against the real policy in LocalizationPolicyTests.
                    services.AddSingleton<ISettingsService>(new StubSettings(languages ?? new[] { "en", "pl" }));
                    services.AddLogging();
                    services.AddRouting();
                    services.AddAuthorization(o => o.AddPolicy("Admin", p => p.RequireRole("admin")));
                    services.AddAuthentication("Bearer")
                        .AddScheme<AuthenticationSchemeOptions, TestAnnouncementsAuthHandler>("Bearer", o => { });
                    TestAnnouncementsAuthHandler.IsAdmin = asAdmin;
                    TestAnnouncementsAuthHandler.IsAuthenticated = authenticated;
                })
                .Configure(app =>
                {
                    app.UseRouting();
                    app.UseAuthentication();
                    app.UseAuthorization();
                    app.UseEndpoints(e => e.MapControllers());
                });
            var server = new TestServer(builder);
            return (server, server.CreateSpaClient(), stub);
        }

        private static async Task<(HttpStatusCode status, string body)> Post(HttpClient client, string json)
        {
            var res = await client.PostAsync(AdminRoute, new StringContent(json, Encoding.UTF8, "application/json"));
            return (res.StatusCode, await res.Content.ReadAsStringAsync());
        }

        private static async Task<(HttpStatusCode status, string body)> Put(HttpClient client, Guid id, string json)
        {
            var res = await client.PutAsync($"{AdminRoute}/{id}", new StringContent(json, Encoding.UTF8, "application/json"));
            return (res.StatusCode, await res.Content.ReadAsStringAsync());
        }

        /// <summary>
        /// Records what the controllers asked for and answers with whatever the test set up. The audience
        /// and slug RULES are asserted against the real service in AnnouncementServiceTests — here the
        /// subject is the HTTP boundary: status codes, headers and the JSON wire format.
        /// </summary>
        private sealed class StubAnnouncements : IAnnouncementService
        {
            public List<ActiveAnnouncementDto> Active { get; } = new();
            public AnnouncementHistoryPage History { get; } = new();
            public int? RequestedTake { get; private set; }
            public string? RequestedCursor { get; private set; }
            public bool HistoryRequested { get; private set; }
            public List<AnnouncementDto> All { get; } = new();
            public HashSet<Guid> Dismissable { get; } = new();
            public HashSet<Guid> Deletable { get; } = new();
            public UpsertAnnouncementRequest? Created { get; private set; }
            public string? CreatedBy { get; private set; }
            public AnnouncementWriteOutcome UpdateOutcome { get; set; } = AnnouncementWriteOutcome.Ok;

            /// <summary>What the controller passed through as the reader's language. Which language is
            /// actually SERVED is the service's rule (asserted against the real one in
            /// AnnouncementServiceTests); here the subject is only that the controller forwards it.</summary>
            public string? RequestedLanguage { get; private set; }

            public Task<IReadOnlyList<ActiveAnnouncementDto>> GetActiveAsync(
                string userId, string? language, CancellationToken ct = default)
            {
                RequestedLanguage = language;
                return Task.FromResult<IReadOnlyList<ActiveAnnouncementDto>>(Active);
            }

            public Task<AnnouncementHistoryPage> GetHistoryAsync(
                string userId, int? take, string? cursor, string? language, CancellationToken ct = default)
            {
                HistoryRequested = true;
                RequestedTake = take;
                RequestedCursor = cursor;
                RequestedLanguage = language;
                return Task.FromResult(History);
            }

            public Task<bool> DismissAsync(Guid announcementId, string userId, CancellationToken ct = default)
                => Task.FromResult(Dismissable.Contains(announcementId));

            public Task<IReadOnlyList<AnnouncementDto>> GetAllAsync(CancellationToken ct = default)
                => Task.FromResult<IReadOnlyList<AnnouncementDto>>(All);

            public Task<AnnouncementDto?> GetByIdAsync(Guid id, CancellationToken ct = default)
                => Task.FromResult(All.FirstOrDefault(a => a.Id == id));

            public Task<AnnouncementWriteResult> CreateAsync(UpsertAnnouncementRequest request, string? adminUserId, CancellationToken ct = default)
            {
                Created = request;
                CreatedBy = adminUserId;
                return Task.FromResult(new AnnouncementWriteResult
                {
                    Outcome = AnnouncementWriteOutcome.Ok,
                    Announcement = new AnnouncementDto
                    {
                        Id = Guid.NewGuid(),
                        Slug = request.Slug,
                        Kind = request.Kind,
                        Title = request.Title ?? new LocalizedText(),
                        BodyMarkdown = request.BodyMarkdown ?? new LocalizedText(),
                        Audience = request.Audience,
                        Severity = request.Severity,
                        Source = AnnouncementSource.Admin,
                        CreatedByUserId = adminUserId
                    }
                });
            }

            public Task<AnnouncementWriteResult> UpdateAsync(Guid id, UpsertAnnouncementRequest request, string? adminUserId, CancellationToken ct = default)
                => Task.FromResult(new AnnouncementWriteResult
                {
                    Outcome = UpdateOutcome,
                    Announcement = UpdateOutcome == AnnouncementWriteOutcome.Ok
                        ? new AnnouncementDto { Id = id, Title = request.Title ?? new LocalizedText() }
                        : null
                });

            public Task<bool> DeleteAsync(Guid id, CancellationToken ct = default)
                => Task.FromResult(Deletable.Contains(id));

            public Task<IReadOnlyCollection<AnnouncementAudience>> ResolveAudiencesAsync(string userId, CancellationToken ct = default)
                => Task.FromResult<IReadOnlyCollection<AnnouncementAudience>>(new[] { AnnouncementAudience.Everyone });
        }

        /// <summary>Just enough settings for the admin controller's completeness check.</summary>
        private sealed class StubSettings : ISettingsService
        {
            private readonly MyHubSettingsModel _model;

            public StubSettings(string[] languages)
                => _model = new MyHubSettingsModel { SupportedLanguages = languages, DefaultLanguage = languages[0] };

            public MyHubSettingsModel Get() => _model;

            public Task Update(MyHubSettingsModel model) => Task.CompletedTask;
        }

        private sealed class TestAnnouncementsAuthHandler : AuthenticationHandler<AuthenticationSchemeOptions>
        {
            public const string UserId = "admin-user-id";
            public static bool IsAdmin = true;
            public static bool IsAuthenticated = true;

            public TestAnnouncementsAuthHandler(IOptionsMonitor<AuthenticationSchemeOptions> o, ILoggerFactory l, UrlEncoder e)
                : base(o, l, e) { }

            protected override Task<AuthenticateResult> HandleAuthenticateAsync()
            {
                if (!IsAuthenticated) return Task.FromResult(AuthenticateResult.NoResult());

                var claims = new List<Claim> { new(ClaimTypes.NameIdentifier, UserId) };
                if (IsAdmin) claims.Add(new Claim(ClaimTypes.Role, "admin"));
                var identity = new ClaimsIdentity(claims, "Test");
                return Task.FromResult(AuthenticateResult.Success(
                    new AuthenticationTicket(new ClaimsPrincipal(identity), "Bearer")));
            }
        }
    }
}
