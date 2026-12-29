using System;
using System.IO;
using System.Linq;
using MyHub.VideoHosting.API;
using Microsoft.AspNetCore.Razor.Hosting;
using Xunit;

namespace MyHub.VideoHosting.Tests.Architecture
{
    /// <summary>
    /// KAN-250 (razor-removal Phase 4): the account UI lives in the SPA. Views remain only for the email templates and
    /// the marketing SSR pages, which are rendered out of band. These guards keep a Razor UI from growing back.
    /// </summary>
    public class RazorRemovalTests
    {
        private static readonly string[] AllowedFolders = { "Templates", "Marketing" };

        [Fact]
        public void No_cshtml_source_outside_templates_and_marketing()
        {
            var views = SourceViews();
            Assert.NotEmpty(views);
            Assert.All(views, v => Assert.Contains(AllowedFolders,
                f => v.StartsWith($"MyHub.VideoHosting.API/{f}/", StringComparison.Ordinal)));
        }

        // The compiled counterpart: also catches views a package (e.g. the Identity Default UI) would add.
        [Fact]
        public void No_compiled_view_outside_templates_and_marketing_and_no_razor_page()
        {
            var items = new RazorCompiledItemLoader().LoadItems(typeof(Program).Assembly);
            Assert.NotEmpty(items);
            Assert.All(items, item =>
            {
                Assert.Contains(AllowedFolders, f => item.Identifier.StartsWith($"/{f}/", StringComparison.Ordinal));
                Assert.Equal("mvc.1.0.view", item.Kind); // a Razor Page is mvc.1.0.razor-page
            });
            Assert.DoesNotContain(typeof(Program).Assembly.GetReferencedAssemblies(), a => a.Name == "Microsoft.AspNetCore.Identity.UI");
        }

        [Fact]
        public void No_remaining_view_links_to_the_identity_pages()
            => Assert.All(SourceViews(), v => Assert.DoesNotContain("/Identity/",
                File.ReadAllText(Path.Combine(RepoRoot(), v)), StringComparison.OrdinalIgnoreCase));

        private static string[] SourceViews()
        {
            var root = RepoRoot();
            return Directory.EnumerateDirectories(root, "MyHub.*")
                .SelectMany(project => Directory.EnumerateFiles(project, "*.cshtml", SearchOption.AllDirectories))
                .Select(f => Path.GetRelativePath(root, f).Replace('\\', '/'))
                .Where(f => !f.Contains("/bin/") && !f.Contains("/obj/"))
                .ToArray();
        }

        private static string RepoRoot()
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir != null && !File.Exists(Path.Combine(dir.FullName, "MyHub.VideoHosting.sln"))) dir = dir.Parent;
            return dir?.FullName ?? throw new InvalidOperationException("repository root not found above the test output");
        }
    }
}
