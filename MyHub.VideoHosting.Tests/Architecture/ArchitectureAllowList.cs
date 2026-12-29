using System.Text.RegularExpressions;

namespace MyHub.VideoHosting.Tests.Architecture
{
    /// <summary>
    /// The explicit list of ADR-001 violations that existed when the architecture tests landed (KAN-193).
    /// Source: <c>architecture-allowlist.txt</c> next to this file (copied to the test output).
    /// One entry per line: <c>rule | entry | who removes it</c>. Lines starting with <c>#</c> are comments.
    /// The list may only shrink: a new violation fails, and so does an entry whose violation is gone.
    /// </summary>
    internal sealed class ArchitectureAllowList
    {
        public const string FileName = "architecture-allowlist.txt";

        private readonly Dictionary<string, HashSet<string>> _byRule = new(StringComparer.Ordinal);

        private ArchitectureAllowList() { }

        public static ArchitectureAllowList Load()
        {
            var path = Path.Combine(AppContext.BaseDirectory, "Architecture", FileName);
            if (!File.Exists(path))
                throw new FileNotFoundException($"Architecture allow-list not found at {path} (it must be copied to the test output).", path);

            var list = new ArchitectureAllowList();
            var lineNo = 0;
            foreach (var raw in File.ReadAllLines(path))
            {
                lineNo++;
                var line = raw.Trim();
                if (line.Length == 0 || line.StartsWith('#')) continue;

                var parts = line.Split('|').Select(p => p.Trim()).ToArray();
                if (parts.Length != 3 || parts.Any(p => p.Length == 0))
                    throw new FormatException($"{FileName}:{lineNo}: expected 'rule | entry | removed by', got '{raw}'.");

                var (rule, entry) = (parts[0], parts[1]);
                if (!ArchitectureRules.All.Contains(rule))
                    throw new FormatException($"{FileName}:{lineNo}: unknown rule '{rule}'. Known: {string.Join(", ", ArchitectureRules.All)}.");

                if (!list._byRule.TryGetValue(rule, out var set))
                    list._byRule[rule] = set = new HashSet<string>(StringComparer.Ordinal);
                if (!set.Add(entry))
                    throw new FormatException($"{FileName}:{lineNo}: duplicate entry '{entry}' for rule '{rule}'.");
            }
            return list;
        }

        public IReadOnlySet<string> For(string rule) =>
            _byRule.TryGetValue(rule, out var set) ? set : new HashSet<string>();

        /// <summary>
        /// Fails when <paramref name="found"/> contains a violation that is not allow-listed (a NEW violation)
        /// or when the allow-list still carries an entry that no longer occurs (a FIXED violation that must
        /// be deleted from the list in the same PR, so the list only shrinks).
        /// </summary>
        public void AssertMatches(string rule, IEnumerable<string> found)
        {
            var actual = new SortedSet<string>(found, StringComparer.Ordinal);
            var allowed = For(rule);

            var added = actual.Where(v => !allowed.Contains(v)).ToList();
            var stale = allowed.Where(a => !actual.Contains(a)).OrderBy(a => a, StringComparer.Ordinal).ToList();

            if (added.Count == 0 && stale.Count == 0) return;

            var message = $"ADR-001 rule '{rule}' (docs/architecture/ADR-001-layered-monolith.md §6):";
            if (added.Count > 0)
                message += $"\n  NEW violations (fix the code; do NOT add them to {FileName}):\n    "
                           + string.Join("\n    ", added);
            if (stale.Count > 0)
                message += $"\n  FIXED violations still allow-listed (delete these lines from {FileName}):\n    "
                           + string.Join("\n    ", stale.Select(s => $"{rule} | {s}"));
            Assert.Fail(message);
        }
    }

    internal static class ArchitectureRules
    {
        /// <summary>ADR-001 §2.2: declared ProjectReference edges between production projects.</summary>
        public const string ProjectReference = "project-reference";

        /// <summary>ADR-001 §2.1 rule 1: no type in *.API.Controllers depends on AppDbContext.</summary>
        public const string ControllerDbContext = "controller-dbcontext";

        /// <summary>ADR-001 §5.1: no [Authorize(Roles = ...)] role literals outside RoleNames.</summary>
        public const string AuthorizeRoles = "authorize-roles";

        /// <summary>ADR-001 §5.4: no .Result / .Wait() / .GetAwaiter().GetResult() in production code.</summary>
        public const string SyncOverAsync = "sync-over-async";

        public static readonly IReadOnlySet<string> All =
            new HashSet<string> { ProjectReference, ControllerDbContext, AuthorizeRoles, SyncOverAsync };
    }

    internal static class RepoLayout
    {
        public const string SolutionFile = "MyHub.VideoHosting.sln";

        private static readonly Regex ProjectLine = new(
            "^Project\\(\"\\{[^}]+\\}\"\\)\\s*=\\s*\"(?<name>[^\"]+)\",\\s*\"(?<path>[^\"]+\\.csproj)\"",
            RegexOptions.Multiline | RegexOptions.Compiled);

        public static string Root { get; } = FindRoot();

        private static string FindRoot()
        {
            for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
                if (File.Exists(Path.Combine(dir.FullName, SolutionFile)))
                    return dir.FullName;
            throw new InvalidOperationException($"Could not find {SolutionFile} above {AppContext.BaseDirectory}.");
        }

        /// <summary>Every C# project in the solution: name -> absolute .csproj path.</summary>
        public static IReadOnlyDictionary<string, string> SolutionProjects()
        {
            var sln = File.ReadAllText(Path.Combine(Root, SolutionFile));
            return ProjectLine.Matches(sln).ToDictionary(
                m => m.Groups["name"].Value,
                m => Path.GetFullPath(Path.Combine(Root, m.Groups["path"].Value.Replace('\\', Path.DirectorySeparatorChar))),
                StringComparer.Ordinal);
        }

        public static bool IsTestProject(string projectName) => projectName.EndsWith("Tests", StringComparison.Ordinal);

        /// <summary>Non-test projects in the solution. Each builds an assembly of the same name.</summary>
        public static IReadOnlyList<string> ProductionProjects() =>
            SolutionProjects().Keys.Where(n => !IsTestProject(n)).OrderBy(n => n, StringComparer.Ordinal).ToList();
    }
}
