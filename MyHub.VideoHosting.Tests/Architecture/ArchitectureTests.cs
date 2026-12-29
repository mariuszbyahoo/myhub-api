using System.Reflection;
using System.Xml.Linq;
using ArchUnitNET.Loader;
using MyHub.VideoHosting.Contracts.Authorization;
using MyHub.VideoHosting.DAL.Contexts;
using Microsoft.AspNetCore.Authorization;
using Mono.Cecil;
using Mono.Cecil.Cil;
using static ArchUnitNET.Fluent.ArchRuleDefinition;

namespace MyHub.VideoHosting.Tests.Architecture
{
    /// <summary>
    /// KAN-193 (A3): ADR-001 (docs/architecture/ADR-001-layered-monolith.md) as executable rules.
    /// Today's violations live in architecture-allowlist.txt; every Phase A ticket deletes the entries it fixes.
    /// A new violation fails the build, and so does an allow-list entry whose violation has been fixed.
    /// </summary>
    public class ArchitectureTests
    {
        private const string Prefix = "MyHub.VideoHosting.";
        private const string Api = Prefix + "API";
        private const string Services = Prefix + "Services";
        private const string Contracts = Prefix + "Contracts";
        private const string Dal = Prefix + "DAL";
        private const string Infrastructure = Prefix + "Infrastructure";
        private const string Dtos = Prefix + "DTOs";
        private const string Hosting = "MyHub.Hosting";
        private const string MailboxService = "MyHub.StripeEvents.MailboxService";
        private const string StripeEventsDtos = "MyHub.StripeEvents.DTOs";

        /// <summary>ADR-001 §2.2, target state. A production project absent from this map (Domain, DAL.Config
        /// today) is "removed in the target state": every reference from or to it is a violation.</summary>
        private static readonly IReadOnlyDictionary<string, string[]> AllowedReferences = new Dictionary<string, string[]>
        {
            [Api] = new[] { Services, Contracts, Dtos, Dal, Infrastructure, Hosting },
            [Services] = new[] { Contracts, Dtos },
            [Contracts] = new[] { Dtos },
            [Dal] = new[] { Contracts, Dtos },
            [Infrastructure] = new[] { Contracts, Dtos, StripeEventsDtos },
            [Dtos] = Array.Empty<string>(),
            [Hosting] = Array.Empty<string>(),
            [MailboxService] = new[] { StripeEventsDtos, Hosting },
            [StripeEventsDtos] = Array.Empty<string>(),
        };

        /// <summary>Production projects that ADR-001 §2.2 removes in the target state.</summary>
        private static readonly IReadOnlySet<string> RemovedInTargetState = new HashSet<string>
        {
            Prefix + "Domain",
            Prefix + "DAL.Config",
        };

        private static readonly Lazy<ArchitectureAllowList> AllowList = new(ArchitectureAllowList.Load);

        [Fact]
        public void Every_production_project_is_classified_by_ADR_001()
        {
            var unknown = RepoLayout.ProductionProjects()
                .Where(p => !AllowedReferences.ContainsKey(p) && !RemovedInTargetState.Contains(p))
                .ToList();

            Assert.True(unknown.Count == 0,
                "Production projects missing from ADR-001 §2.2 (add them to the ADR table and to AllowedReferences): "
                + string.Join(", ", unknown));
        }

        /// <summary>ADR-001 §2.2. Reads the declared ProjectReferences from the .csproj files rather than the
        /// compiled assembly references: the compiler drops references that no code uses, which would hide
        /// e.g. the unused Domain -> DAL edge the ADR calls out.</summary>
        [Fact]
        public void Project_references_follow_the_layer_rules()
        {
            var projects = RepoLayout.SolutionProjects();
            var violations = new List<string>();

            foreach (var (name, csproj) in projects.Where(p => !RepoLayout.IsTestProject(p.Key)))
            {
                AllowedReferences.TryGetValue(name, out var allowed);
                foreach (var target in DeclaredProjectReferences(csproj))
                {
                    if (allowed == null || !allowed.Contains(target))
                        violations.Add($"{name} -> {target}");
                }
            }

            AllowList.Value.AssertMatches(ArchitectureRules.ProjectReference, violations);
        }

        /// <summary>ADR-001 §2.1 rule 1: controllers talk to services, never to AppDbContext.</summary>
        [Fact]
        public void Controllers_do_not_depend_on_AppDbContext()
        {
            var apiAssembly = Assembly.Load(Api);
            var architecture = new ArchLoader()
                .LoadAssemblies(apiAssembly, typeof(AppDbContext).Assembly)
                .Build();

            var rule = Types().That().ResideInNamespace(Api + ".Controllers")
                .Should().NotDependOnAny(typeof(AppDbContext));

            var failing = rule.Evaluate(architecture)
                .Where(r => !r.Passed)
                .Select(r => OuterTypeName(((ArchUnitNET.Domain.IHasName)r.EvaluatedObject).FullName))
                .Distinct();

            AllowList.Value.AssertMatches(ArchitectureRules.ControllerDbContext, failing);
        }

        /// <summary>ADR-001 §5.1: authorize by named policy (Policy = RoleNames.XxxPolicy), not by role strings.
        /// A Roles value is accepted only if it equals a constant declared in RoleNames — the compiled
        /// attribute cannot tell a literal "admin" from RoleNames.Admin, so that one case is allowed.
        /// Combined/case-variant strings ("admin,ADMIN") and per-controller constants are violations.</summary>
        [Fact]
        public void Authorize_roles_come_from_RoleNames_only()
        {
            var roleConstants = typeof(RoleNames)
                .GetFields(BindingFlags.Public | BindingFlags.Static)
                .Where(f => f.IsLiteral && f.FieldType == typeof(string))
                .Select(f => (string)f.GetRawConstantValue()!)
                .ToHashSet(StringComparer.Ordinal);

            var violations = new HashSet<string>(StringComparer.Ordinal);
            foreach (var assembly in ProductionAssemblies())
            {
                foreach (var type in LoadableTypes(assembly))
                {
                    var members = new List<MemberInfo> { type };
                    members.AddRange(type.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance
                                                     | BindingFlags.Static | BindingFlags.DeclaredOnly));

                    var bad = members
                        .SelectMany(m => m.GetCustomAttributes<AuthorizeAttribute>(inherit: false))
                        .Any(a => a.Roles != null && !roleConstants.Contains(a.Roles));
                    if (bad)
                        violations.Add(OuterTypeName(type.FullName!));
                }
            }

            AllowList.Value.AssertMatches(ArchitectureRules.AuthorizeRoles, violations);
        }

        /// <summary>ADR-001 §5.4: no blocking on tasks in production code. Scans IL for calls to
        /// Task&lt;T&gt;.Result / ValueTask&lt;T&gt;.Result, Task.Wait/WaitAll/WaitAny and awaiter
        /// GetResult(). GetResult() inside an async state machine's MoveNext is how the compiler implements
        /// <c>await</c>, so it is ignored there (a hand-written .GetAwaiter().GetResult() inside an async
        /// method is therefore not detected); .Result and .Wait() are flagged everywhere.</summary>
        [Fact]
        public void No_sync_over_async_in_production_code()
        {
            var violations = new HashSet<string>(StringComparer.Ordinal);
            foreach (var assembly in ProductionAssemblies())
            {
                using var module = ModuleDefinition.ReadModule(assembly.Location);
                foreach (var type in module.GetTypes())
                {
                    var isStateMachine = type.Interfaces.Any(i =>
                        i.InterfaceType.FullName == "System.Runtime.CompilerServices.IAsyncStateMachine");

                    foreach (var method in type.Methods.Where(m => m.HasBody))
                    {
                        // The compiler-synthesized entry point for `async Task Main` is literally
                        // Main(args).GetAwaiter().GetResult().
                        if (method.Name == "<Main>") continue;

                        var inMoveNext = isStateMachine && method.Name == "MoveNext";
                        if (method.Body.Instructions.Any(i => IsBlockingCall(i, inMoveNext)))
                            violations.Add(OuterTypeName(type));
                    }
                }
            }

            AllowList.Value.AssertMatches(ArchitectureRules.SyncOverAsync, violations);
        }

        private static bool IsBlockingCall(Instruction instruction, bool inAsyncMoveNext)
        {
            if (instruction.OpCode.Code is not (Code.Call or Code.Callvirt) || instruction.Operand is not MethodReference callee)
                return false;

            var declaring = callee.DeclaringType.GetElementType().FullName;
            switch (declaring)
            {
                case "System.Threading.Tasks.Task`1":
                case "System.Threading.Tasks.ValueTask`1":
                    return callee.Name == "get_Result";
                case "System.Threading.Tasks.Task":
                    return callee.Name is "Wait" or "WaitAll" or "WaitAny";
            }

            return !inAsyncMoveNext
                   && callee.Name == "GetResult"
                   && declaring.StartsWith("System.Runtime.CompilerServices.", StringComparison.Ordinal)
                   && declaring.Contains("Awaiter", StringComparison.Ordinal);
        }

        private static IEnumerable<string> DeclaredProjectReferences(string csproj)
        {
            var dir = Path.GetDirectoryName(csproj)!;
            return XDocument.Load(csproj)
                .Descendants()
                .Where(e => e.Name.LocalName == "ProjectReference")
                .Select(e => (string?)e.Attribute("Include"))
                .Where(include => !string.IsNullOrWhiteSpace(include))
                .Select(include => Path.GetFileNameWithoutExtension(
                    Path.GetFullPath(Path.Combine(dir, include!.Replace('\\', Path.DirectorySeparatorChar)))));
        }

        private static IEnumerable<Assembly> ProductionAssemblies()
        {
            foreach (var name in RepoLayout.ProductionProjects())
            {
                var path = Path.Combine(AppContext.BaseDirectory, name + ".dll");
                Assert.True(File.Exists(path),
                    $"{name}.dll is not in the test output; the Tests project must reference it (directly or transitively).");
                yield return Assembly.Load(name);
            }
        }

        private static IEnumerable<System.Type> LoadableTypes(Assembly assembly)
        {
            try { return assembly.GetTypes(); }
            catch (ReflectionTypeLoadException e) { return e.Types.Where(t => t != null)!; }
        }

        /// <summary>Collapses compiler-generated nested types (lambdas, async state machines) onto the type the
        /// developer wrote, so allow-list entries are the source type names.</summary>
        private static string OuterTypeName(string fullName)
        {
            var generated = fullName.IndexOf("+<", StringComparison.Ordinal);
            return generated >= 0 ? fullName[..generated] : fullName;
        }

        private static string OuterTypeName(TypeDefinition type)
        {
            while (type.DeclaringType != null && type.Name.StartsWith('<'))
                type = type.DeclaringType;
            return type.FullName.Replace('/', '+');
        }
    }
}
