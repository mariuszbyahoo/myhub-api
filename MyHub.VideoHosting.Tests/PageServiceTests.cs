using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyHub.VideoHosting.Contracts.Services;
using MyHub.VideoHosting.DAL.Contexts;
using MyHub.VideoHosting.DTOs.Pages;
using MyHub.VideoHosting.DTOs.Sections;
using MyHub.VideoHosting.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Xunit;

namespace MyHub.VideoHosting.Tests
{
    // The L3a Draft/Publish authoring logic over EF InMemory + a real MemoryCache: create, draft-only saves
    // that don't touch the published view, atomic publish that copies Draft->Published and invalidates the
    // cache, and delete. (The jsonb key-reorder path is exercised by the integration host against real
    // Postgres; here the focus is the state machine + cache behaviour.)
    public class PageServiceTests
    {
        private static AppDbContext NewDb() => new AppDbContext(
            new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        private static IMemoryCache NewCache() => new MemoryCache(new MemoryCacheOptions());

        private static List<Section> Doc(string heading) =>
            new() { new HeroSection { Heading = heading } };

        [Fact]
        public async Task Create_then_duplicate_slug_conflicts()
        {
            var svc = new PageService(NewDb(), NewCache());
            Assert.Equal(PageMutationOutcome.Ok, await svc.CreatePage("about-us", "About us"));
            Assert.Equal(PageMutationOutcome.SlugConflict, await svc.CreatePage("about-us", "Dup"));
        }

        [Fact]
        public async Task A_new_page_is_unpublished_until_first_publish()
        {
            var svc = new PageService(NewDb(), NewCache());
            await svc.CreatePage("p", "P");

            Assert.Null(await svc.GetPublishedBySlug("p"));           // no published doc yet -> public 404
            Assert.NotNull(await svc.GetDraft("p"));                  // but the draft exists (empty)
            Assert.Empty((await svc.GetDraft("p"))!.Sections);
        }

        [Fact]
        public async Task SaveDraft_touches_draft_only_the_published_view_is_unchanged()
        {
            var svc = new PageService(NewDb(), NewCache());
            await svc.CreatePage("p", "P");
            await svc.SaveDraft("p", Doc("v1"));
            await svc.Publish("p");                                   // published = v1

            await svc.SaveDraft("p", Doc("v2"));                     // draft = v2, published still v1

            var published = await svc.GetPublishedBySlug("p");
            var draft = await svc.GetDraft("p");
            Assert.Equal("v1", ((HeroSection)published!.Sections[0]).Heading); // draft did NOT leak
            Assert.Equal("v2", ((HeroSection)draft!.Sections[0]).Heading);
        }

        [Fact]
        public async Task Publish_copies_draft_to_published_and_invalidates_the_cache()
        {
            var svc = new PageService(NewDb(), NewCache());
            await svc.CreatePage("p", "P");
            await svc.SaveDraft("p", Doc("v1"));
            await svc.Publish("p");
            Assert.Equal("v1", ((HeroSection)(await svc.GetPublishedBySlug("p"))!.Sections[0]).Heading); // caches v1

            await svc.SaveDraft("p", Doc("v2"));
            await svc.Publish("p"); // must invalidate the cached v1

            Assert.Equal("v2", ((HeroSection)(await svc.GetPublishedBySlug("p"))!.Sections[0]).Heading);
        }

        [Fact]
        public async Task Save_publish_delete_on_a_missing_page_are_NotFound()
        {
            var svc = new PageService(NewDb(), NewCache());
            Assert.Equal(PageMutationOutcome.NotFound, await svc.SaveDraft("nope", Doc("x")));
            Assert.Equal(PageMutationOutcome.NotFound, await svc.Publish("nope"));
            Assert.Equal(PageMutationOutcome.NotFound, await svc.DeletePage("nope"));
            Assert.Null(await svc.GetDraft("nope"));
        }

        [Fact]
        public async Task Delete_removes_the_page()
        {
            var svc = new PageService(NewDb(), NewCache());
            await svc.CreatePage("p", "P");
            await svc.SaveDraft("p", Doc("v1"));
            await svc.Publish("p");

            Assert.Equal(PageMutationOutcome.Ok, await svc.DeletePage("p"));
            Assert.Null(await svc.GetDraft("p"));
            Assert.Null(await svc.GetPublishedBySlug("p"));
            Assert.Equal(PageMutationOutcome.NotFound, await svc.DeletePage("p")); // idempotent-ish: gone
        }

        private static UpdatePageMetaRequest Meta(
            string title, string? desc = null, string? og = null,
            PageRenderMode mode = PageRenderMode.InAppCsr, bool showInNav = false,
            int navOrder = 0, string? navCategory = null) =>
            new()
            {
                Title = title, MetaDescription = desc, OgImageKey = og,
                RenderMode = mode, ShowInNav = showInNav, NavOrder = navOrder, NavCategory = navCategory,
            };

        [Fact]
        public async Task UpdateMeta_persists_and_missing_page_is_NotFound()
        {
            var svc = new PageService(NewDb(), NewCache());
            await svc.CreatePage("p", "Old title");

            Assert.Equal(PageMutationOutcome.Ok, await svc.UpdateMeta("p", Meta("New title", "New desc", "https://cdn/og.jpg")));
            var draft = await svc.GetDraft("p");
            Assert.Equal("New title", draft!.Title);
            Assert.Equal("New desc", draft.MetaDescription);
            Assert.Equal("https://cdn/og.jpg", draft.OgImageKey);

            // Blank meta normalizes to null.
            await svc.UpdateMeta("p", Meta("T", "  ", ""));
            var draft2 = await svc.GetDraft("p");
            Assert.Null(draft2!.MetaDescription);
            Assert.Null(draft2.OgImageKey);

            Assert.Equal(PageMutationOutcome.NotFound, await svc.UpdateMeta("nope", Meta("x")));
        }

        [Fact]
        public async Task UpdateMeta_persists_the_page_type_fields()
        {
            var db = NewDb();
            var svc = new PageService(db, NewCache());
            await svc.CreatePage("p", "P");

            // A new page defaults to InAppCsr / not-in-nav.
            var created = db.Pages.Single(p => p.Slug == "p");
            Assert.Equal(PageRenderMode.InAppCsr, created.RenderMode);
            Assert.False(created.ShowInNav);
            Assert.Equal(0, created.NavOrder);
            Assert.Null(created.NavCategory);
            Assert.Null(created.CleanUrl);

            Assert.Equal(PageMutationOutcome.Ok, await svc.UpdateMeta("p",
                Meta("P", mode: PageRenderMode.MarketingSsr, showInNav: true, navOrder: 5, navCategory: "Docs")));

            var saved = db.Pages.Single(p => p.Slug == "p");
            Assert.Equal(PageRenderMode.MarketingSsr, saved.RenderMode);
            Assert.True(saved.ShowInNav);
            Assert.Equal(5, saved.NavOrder);
            Assert.Equal("Docs", saved.NavCategory);
            Assert.Null(saved.CleanUrl); // CleanUrl is NOT settable via the meta request

            // Blank NavCategory normalizes to null.
            await svc.UpdateMeta("p", Meta("P", navCategory: "   "));
            Assert.Null(db.Pages.Single(p => p.Slug == "p").NavCategory);
        }

        [Fact]
        public async Task ListPages_reports_publish_state()
        {
            var svc = new PageService(NewDb(), NewCache());
            await svc.CreatePage("draft-page", "Draft");
            await svc.CreatePage("live-page", "Live");
            await svc.SaveDraft("live-page", Doc("v1"));
            await svc.Publish("live-page");

            var list = await svc.ListPages();
            Assert.False(list.Single(p => p.Slug == "draft-page").IsPublished);
            Assert.True(list.Single(p => p.Slug == "live-page").IsPublished);
        }
    }
}
