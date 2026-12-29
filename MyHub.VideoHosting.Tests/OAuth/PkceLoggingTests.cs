using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using MyHub.VideoHosting.API.Controllers;
using Xunit;

namespace MyHub.VideoHosting.Tests.OAuth
{
    // KAN-83: the code_verifier is the PKCE secret and the authorization code is its pair — neither may reach a log
    // sink (p0-auth-code-single-use-spec §2.8). AuthController logs a SHA256 fingerprint of the code instead.
    public class PkceLoggingTests
    {
        [Fact]
        public void CodeFingerprint_is_8_uppercase_hex_chars_and_does_not_contain_the_code()
        {
            var code = "AbC123-authorization-code-value";

            var fp = AuthController.CodeFingerprint(code);

            Assert.Matches("^[0-9A-F]{8}$", fp);
            Assert.DoesNotContain(fp, code, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public void CodeFingerprint_is_stable_for_the_same_code_and_differs_between_codes()
        {
            Assert.Equal(AuthController.CodeFingerprint("code-one"), AuthController.CodeFingerprint("code-one"));
            Assert.NotEqual(AuthController.CodeFingerprint("code-one"), AuthController.CodeFingerprint("code-two"));
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        public void CodeFingerprint_of_a_missing_code_is_a_dash(string? code)
        {
            Assert.Equal("-", AuthController.CodeFingerprint(code));
        }

        [Fact]
        public void No_logger_call_in_production_code_mentions_PKCE_material()
        {
            var root = FindRepoRoot();
            var logCall = new Regex(@"\.Log(Trace|Debug|Information|Warning|Error|Critical)\s*\(.*", RegexOptions.Compiled);
            var forbidden = new Regex(@"code_verifier|code_challenge\b|CodeChallenge\b|CodeVerifier\b|\{\s*code\s*\}|nameof\(code\)", RegexOptions.Compiled);

            var offenders = Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories)
                .Where(p => !IsExcluded(p))
                .SelectMany(p => File.ReadLines(p).Select((line, i) => (p, i, line)))
                .Where(x => logCall.Match(x.line) is { Success: true } m && forbidden.IsMatch(m.Value))
                .Select(x => $"{Path.GetRelativePath(root, x.p)}:{x.i + 1}: {x.line.Trim()}")
                .ToList();

            Assert.True(offenders.Count == 0, "PKCE material in log calls:\n" + string.Join("\n", offenders));
        }

        private static bool IsExcluded(string path)
        {
            var parts = path.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            return parts.Any(s => s is "bin" or "obj" or "Migrations" || s.EndsWith("Tests", StringComparison.Ordinal));
        }

        private static string FindRepoRoot()
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir != null && !File.Exists(Path.Combine(dir.FullName, "MyHub.VideoHosting.sln")))
                dir = dir.Parent;
            return dir?.FullName ?? throw new InvalidOperationException("Repo root (MyHub.VideoHosting.sln) not found");
        }
    }
}
