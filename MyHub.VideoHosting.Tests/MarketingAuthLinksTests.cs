using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using MyHub.VideoHosting.API.Auth;
using MyHub.VideoHosting.API.Controllers;
using MyHub.VideoHosting.API.Helpers;
using MyHub.VideoHosting.API.Marketing;
using MyHub.VideoHosting.Contracts.Payments;
using MyHub.VideoHosting.Contracts.Services;
using MyHub.VideoHosting.DTOs.Pages;
using MyHub.VideoHosting.DTOs.Sections;
using MyHub.VideoHosting.DTOs.Settings;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MyHub.VideoHosting.Tests
{
    // RR-API-22 (KAN-232): the rendered SSR marketing page (GET /pages/{slug}) takes every auth link from
    // IAccountLinkBuilder — the hub header's Register / Manage / Log out and the Register CTA. The HTML
    // carries no /Identity/ link at all.
    public class MarketingAuthLinksTests
    {
        private const string ApiUrl = "https://api.acme.example.com";
        private const string SpaBase = "https://acme.example.com";

        [Fact]
        public async Task Rendered_hub_page_contains_no_identity_links()
        {
            using var host = new Host();

            var html = await host.GetHtml("/pages/about");

            Assert.DoesNotContain("/identity/", html, StringComparison.OrdinalIgnoreCase);
            Assert.Contains($"href=\"{SpaBase}/account/register\"", html);           // header Register + CTA
            Assert.Contains($"\"{SpaBase}/account/manage\"", html);                   // account menu (JS constant)
            Assert.Contains($"\"{SpaBase}/logout\"", html);                           // log out (JS constant)
            Assert.Contains("href=\"/login\"", html);                                 // unchanged Log in
        }

        private sealed class Host : IDisposable
        {
            private readonly TestServer _server;
            private readonly HttpClient _client;

            public Host()
            {
                var values = new Dictionary<string, string?>
                {
                    ["ApiUrl"] = ApiUrl,
                    ["ClientUrl"] = SpaBase,
                    ["ClientId"] = "client-1",
                    ["Auth:RegistrableDomain"] = "acme.example.com",
                };
                var links = new AccountLinkBuilder(
                    AuthOptions.Read(new ConfigurationBuilder().AddInMemoryCollection(values).Build(), isDevelopment: false));

                var builder = new WebHostBuilder()
                    .ConfigureAppConfiguration(c => c.AddInMemoryCollection(values))
                    .ConfigureServices(services =>
                    {
                        services.AddControllersWithViews().AddApplicationPart(typeof(PagesController).Assembly);
                        services.AddSingleton<ISettingsService>(new StubSettings());
                        services.AddSingleton<IPageService>(new StubPages());
                        services.AddSingleton<IAccountLinkBuilder>(links);
                        services.AddSingleton<ICtaLinkResolver>(new CtaLinkResolver(links, SpaBase, PaymentMode.None));
                        services.AddScoped<ISectionRenderer, SectionRenderer>();
                        services.AddScoped<IEntryNoticeRenderer, EntryNoticeRenderer>();
                        services.AddLogging();
                        services.AddRouting();
                    })
                    .Configure(app =>
                    {
                        app.UseRouting();
                        app.UseEndpoints(e => e.MapControllers());
                    });
                _server = new TestServer(builder);
                _client = _server.CreateClient();
            }

            public async Task<string> GetHtml(string route)
            {
                var res = await _client.GetAsync(route);
                Assert.Equal(HttpStatusCode.OK, res.StatusCode);
                return await res.Content.ReadAsStringAsync();
            }

            public void Dispose()
            {
                _client.Dispose();
                _server.Dispose();
            }
        }

        private sealed class StubSettings : ISettingsService
        {
            private readonly MyHubSettingsModel _model = new() { SupportedLanguages = new[] { "en" }, DefaultLanguage = "en" };
            public StubSettings() => _model.EntryNotice.Enabled = false;
            public MyHubSettingsModel Get() => _model;
            public Task Update(MyHubSettingsModel model) => throw new NotSupportedException();
        }

        private sealed class StubPages : IPageService
        {
            public Task<PublishedPage?> GetPublishedBySlug(string slug) => Task.FromResult<PublishedPage?>(
                slug == "about"
                    ? new PublishedPage
                    {
                        Slug = "about",
                        Title = "About",
                        Sections = new List<Section>
                        {
                            new HeroSection { Heading = "About hero", Cta = new Cta { Mode = CtaMode.Register, Label = "Join" } }
                        }
                    }
                    : null);

            public Task<PublishedPage?> GetHome() => GetPublishedBySlug("about");
            public void Invalidate(string slug) { }
            public Task<IReadOnlyList<PageNavItem>> GetNav() => throw new NotSupportedException();
            public Task<IReadOnlyList<PageSummary>> ListPages() => throw new NotSupportedException();
            public Task<PageMutationOutcome> CreatePage(string slug, string title) => throw new NotSupportedException();
            public Task<PublishedPage?> GetDraft(string slug) => throw new NotSupportedException();
            public Task<PageMutationOutcome> SaveDraft(string slug, IReadOnlyList<Section> sections) => throw new NotSupportedException();
            public Task<PageMutationOutcome> Publish(string slug) => throw new NotSupportedException();
            public Task<PageMutationOutcome> DeletePage(string slug) => throw new NotSupportedException();
            public Task<PageMutationOutcome> UpdateMeta(string slug, UpdatePageMetaRequest request) => throw new NotSupportedException();
        }
    }
}
