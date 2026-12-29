# Package advisories (NuGet)

## The gate

The PR checks (`.github/workflows/pr-build.yml`, job "Build solution + unit tests", step "Restore") restore the
solution with NuGet's audit on for every package, direct and transitive:

```
dotnet restore MyHub.VideoHosting.sln -p:NuGetAudit=true -p:NuGetAuditMode=all "-warnaserror:NU1903;NU1904"
```

- A **high** (`NU1903`) or **critical** (`NU1904`) advisory is an error and fails the check.
- A **low** (`NU1901`) or **moderate** (`NU1902`) advisory stays a warning in the log. Fix it in the next package
  update; it does not block a merge.
- Run the same command locally before pushing a package change.

## Fixing an advisory

1. Find who brings the package in: `dotnet nuget why MyHub.VideoHosting.sln <Package>`.
2. Direct package: raise its `PackageVersion` in `Directory.Packages.props` to the nearest patched version in the
   same major version.
3. Transitive package: raise the package that brings it in, if a version of it with a patched dependency exists in
   the same major version. Otherwise pin the patched version in the "Security pins" group of
   `Directory.Packages.props` and reference it (without a version) from the project that references the parent,
   with a comment naming the advisory.
4. A patched version can require newer versions of its own dependencies; raise those pins to the minimum it asks for
   (NU1605 "Detected package downgrade" says which) and nothing else.

## Recording a justified exception

Only when no patched version exists, and only in the project that resolves the package (test projects first):

1. In that project's `.csproj` add, with a comment that says why it is safe and when to remove it:

   ```xml
   <ItemGroup>
     <!-- <package> <version>, via <parent>: no patched version in <major line> as of <date>. Reached only by
          <what uses it>; not shipped. Remove when <parent> <version> is out. -->
     <NuGetAuditSuppress Include="https://github.com/advisories/GHSA-xxxx-xxxx-xxxx" />
   </ItemGroup>
   ```

   One element per advisory URL, exactly as NuGet prints it. Never in `Directory.Packages.props` or a
   `Directory.Build.props`, which would hide the advisory in every project.
2. Add a row to the table below.

| project | package | version | advisory | severity | reason | added |
|---|---|---|---|---|---|---|
| — | — | — | — | — | none at present | — |

## 2026-12-24 update

Before (restore of the solution, `NuGetAuditMode=all`):

| package | version | severity | advisory | direct in | transitive in |
|---|---|---|---|---|---|
| Microsoft.Bcl.Cryptography | 10.0.2 | high | GHSA-jhxf-6qff-p2jg | — | API, Services, Tests, IntegrationTests (via Microsoft.IdentityModel.Tokens 8.23.0) |
| Microsoft.Extensions.Identity.Core | 10.0.14 | high | GHSA-fq9x-gv3c-8fxr | — | DAL, DAL.Config, Domain, IntegrationTests (via Identity.EntityFrameworkCore) |
| Microsoft.Extensions.Identity.Core | 10.0.14 | moderate | GHSA-47j5-f64q-w7xc | — | same |
| Microsoft.AspNetCore.Identity.EntityFrameworkCore | 10.0.14 | moderate | GHSA-47j5-f64q-w7xc | API, DAL | DAL.Config, Domain, Services, Tests, IntegrationTests |
| MailKit | 4.13.0 | moderate | GHSA-9j88-vvj5-vhgr | API | Tests, IntegrationTests |
| MimeKit | 4.13.0 | moderate | GHSA-g7hc-96xr-gvvx | API | Tests, IntegrationTests |
| SSH.NET | 2023.0.0 | high | GHSA-mggc-4xg6-vcxf | — | IntegrationTests only (via Testcontainers 4.0.0) |
| SSH.NET | 2023.0.0 | high | GHSA-q939-rpr3-3284 | — | same |

Changes:

| package | from | to | why |
|---|---|---|---|
| Microsoft.AspNetCore.Identity.EntityFrameworkCore | 10.0.14 | 10.0.16 | first patched; brings Microsoft.Extensions.Identity.Core 10.0.16 |
| Microsoft.EntityFrameworkCore.Relational | 10.0.14 | 10.0.16 | required by Identity.EntityFrameworkCore 10.0.16 (no advisory of its own) |
| Microsoft.Extensions.Configuration.Binder | 10.0.14 | 10.0.16 | required by Identity.EntityFrameworkCore 10.0.16 (no advisory of its own) |
| Microsoft.Bcl.Cryptography | 10.0.2 (transitive) | 10.0.16 (pinned, referenced by Services) | first patched; raising Microsoft.IdentityModel.Tokens would update a package without an advisory |
| MailKit | 4.13.0 | 4.16.0 | first patched |
| MimeKit | 4.13.0 | 4.16.0 | first patched is 4.15.1, but MailKit 4.16.0 requires MimeKit >= 4.16.0 |
| Testcontainers.PostgreSql | 4.0.0 | 4.14.0 | first version whose Testcontainers requires a patched SSH.NET (2026.0.0) |

After: no advisories in any project. No exception recorded.
