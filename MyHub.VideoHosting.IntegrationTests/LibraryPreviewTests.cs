using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using MyHub.VideoHosting.Contracts.Infrastructure.Storage;
using MyHub.VideoHosting.DAL.Contexts;
using MyHub.VideoHosting.DAL.DAOs;
using MyHub.VideoHosting.DTOs.Sections;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MyHub.VideoHosting.IntegrationTests
{
    // The libraryPreview section, server-rendered: the newest films of the library with their Free / Members label,
    // each linking to the library. Nothing about a film is stored in the page document.
    [Collection("app")]
    public class LibraryPreviewTests : IAsyncLifetime
    {
        private readonly AppFixture _app;
        public LibraryPreviewTests(AppFixture app) => _app = app;

        // The films are the newest in a database the other tests share: each test removes its own, so the order does not matter.
        private readonly List<Guid> _films = new();
        public Task InitializeAsync() => Task.CompletedTask;
        public async Task DisposeAsync()
        {
            using var scope = _app.NewScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            await db.VideosMetadata.Where(v => _films.Contains(v.Id)).ExecuteDeleteAsync();
        }

        private async Task SeedFilmAsync(string title, bool isPublic, DateTimeOffset createdOn)
        {
            var id = Guid.NewGuid();
            _films.Add(id);
            using var scope = _app.NewScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.VideosMetadata.Add(new VideoMetadata
            {
                Id = id, Name = title, Description = "", Length = "", ThumbnailName = id + ".jpg", BlobUrl = "", CreatedOn = createdOn,
                IsPublic = isPublic, IncludedInSubscription = !isPublic, VideoFormat = VideoFormat.TwoD,
                HlsMasterPlaylistPath = $"videos/{id}/master.m3u8", JobId = id,
            });
            await db.SaveChangesAsync();
        }

        private async Task<string> RenderAsync(string slug, params Section[] sections)
        {
            using (var scope = _app.NewScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var existing = await db.Pages.FirstOrDefaultAsync(p => p.Slug == slug);
                if (existing != null) { db.Pages.Remove(existing); await db.SaveChangesAsync(); }
                var doc = sections.ToList();
                var now = DateTime.UtcNow;
                db.Pages.Add(new Page { Slug = slug, IsHome = false, Title = "LP", PublishedDoc = doc, DraftDoc = doc, UpdatedAt = now, PublishedAt = now });
                await db.SaveChangesAsync();
            }
            var res = await _app.Client.GetAsync("/pages/" + slug);
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            return await res.Content.ReadAsStringAsync();
        }

        private static int Tiles(string html) => html.Split("mk-library-tile\"").Length - 1;

        [Fact]
        public async Task Shows_the_newest_films_with_their_label_and_links_each_to_the_library_and_stores_nothing_in_the_page()
        {
            var t = DateTimeOffset.UtcNow.AddDays(1); // newer than any film another test has put in the shared database
            await SeedFilmAsync("LpOldest", isPublic: true, t);
            await SeedFilmAsync("LpMiddleFree", isPublic: true, t.AddMinutes(1));
            await SeedFilmAsync("LpNewestGated", isPublic: false, t.AddMinutes(2));

            var html = await RenderAsync("lp-newest", new LibraryPreviewSection { Heading = "LpHeading", Count = 3 });

            Assert.Contains("LpHeading", html);
            Assert.Equal(3, Tiles(html));
            Assert.True(html.IndexOf("LpNewestGated", StringComparison.Ordinal) < html.IndexOf("LpMiddleFree", StringComparison.Ordinal));
            Assert.True(html.IndexOf("LpMiddleFree", StringComparison.Ordinal) < html.IndexOf("LpOldest", StringComparison.Ordinal));
            var anchors = System.Text.RegularExpressions.Regex.Matches(html, "<a [^>]*mk-library-tile[^>]*>").Select(m => m.Value).ToList();
            Assert.Equal(3, anchors.Count);
            // the page is served by the API, the library by the app: the link carries the app's origin
            Assert.All(anchors, a => Assert.Matches("href=\"https://[^\"/]+/library\"", a));
            Assert.Contains("mk-is-free", html);
            Assert.Contains("mk-is-members", html);
            Assert.DoesNotContain("<p class=\"mk-muted mk-library-empty\"", html);
            Assert.DoesNotContain("token=", html);
            Assert.DoesNotContain("master.m3u8", html);
        }

        [Fact]
        public async Task Shows_at_most_the_count_it_was_given_and_clamps_it_to_three_to_nine()
        {
            var t = DateTimeOffset.UtcNow.AddDays(2);
            for (var i = 0; i < 11; i++) await SeedFilmAsync("LpMany" + i, isPublic: i % 2 == 0, t.AddMinutes(i));

            Assert.Equal(3, Tiles(await RenderAsync("lp-three", new LibraryPreviewSection { Count = 3 })));
            Assert.Equal(6, Tiles(await RenderAsync("lp-default", new LibraryPreviewSection())));
            Assert.Equal(9, Tiles(await RenderAsync("lp-nine", new LibraryPreviewSection { Count = 9 })));
            Assert.Equal(9, Tiles(await RenderAsync("lp-clamped-high", new LibraryPreviewSection { Count = 50 })));
            Assert.Equal(3, Tiles(await RenderAsync("lp-clamped-low", new LibraryPreviewSection { Count = 0 })));
        }

        [Fact]
        public async Task Works_inside_a_column_next_to_other_blocks()
        {
            await SeedFilmAsync("LpColumnFilm", isPublic: true, DateTimeOffset.UtcNow.AddDays(3));
            var html = await RenderAsync("lp-columns", new ColumnsSection
            {
                Ratio = ColumnsSection.Ratio32,
                Columns =
                {
                    new SectionColumn { Blocks = { new RichTextSection { Body = "LpLeftText" } } },
                    new SectionColumn { Blocks = { new LibraryPreviewSection { Count = 3 } } },
                },
            });
            Assert.Contains("LpLeftText", html);
            Assert.Contains("LpColumnFilm", html);              // the newest film of the shared database
            Assert.InRange(Tiles(html), 1, 3);                  // others may exist; never more than the count
        }
    }
}
