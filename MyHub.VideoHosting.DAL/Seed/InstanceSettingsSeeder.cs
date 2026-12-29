using MyHub.VideoHosting.Contracts.Services;
using MyHub.VideoHosting.DTOs.Settings;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;

namespace MyHub.VideoHosting.DAL.Seed
{
    /// <summary>
    /// The shape of the per-instance settings seed file (<c>InstanceSeed:Path</c>). Only the slices this
    /// seeder owns; both are optional, and a present slice REPLACES the stored slice wholesale, unless
    /// <see cref="SeedMigrations"/> covers the file's version.
    /// </summary>
    public sealed class InstanceSeedFile
    {
        /// <summary>Raised by the operator to re-apply the file; must be at least 1.</summary>
        public int SeedVersion { get; set; }

        /// <summary>Same camelCase shape as <c>branding</c> on GET /Settings. Null = leave untouched.</summary>
        public BrandingModel? Branding { get; set; }

        /// <summary>Same camelCase shape as <c>entryNotice</c> on GET /Settings. Null = leave untouched.</summary>
        public EntryNoticeModel? EntryNotice { get; set; }

        /// <summary>
        /// Targeted changes for an instance that is already seeded. When the file's own <see cref="SeedVersion"/> is
        /// listed, such an instance gets only the listed changes above its stored version, and every other setting
        /// (admin edits included) stays. A fresh instance gets the full slices and ignores this.
        /// </summary>
        public List<InstanceSeedMigration>? SeedMigrations { get; set; }
    }

    /// <summary>What one seed version changes on an instance that already runs an earlier one.</summary>
    public sealed class InstanceSeedMigration
    {
        public int Version { get; set; }

        /// <summary>A JSON merge patch (RFC 7396) for the stored branding: only the fields named here change, null clears one.</summary>
        public JsonObject? Branding { get; set; }
    }

    /// <summary>What a startup run of <see cref="InstanceSettingsSeeder"/> did.</summary>
    public enum InstanceSeedOutcome
    {
        /// <summary>No <c>InstanceSeed:Path</c> configured.</summary>
        NotConfigured,
        /// <summary>A path is configured but no file is there.</summary>
        FileMissing,
        /// <summary>The file's version is not higher than the stored one — nothing written.</summary>
        UpToDate,
        /// <summary>The slices, or the targeted changes, were written and the stored version raised.</summary>
        Applied,
        /// <summary>The file was unreadable or failed validation outside Production — nothing written.</summary>
        Rejected
    }

    /// <summary>
    /// Applies the per-instance settings seed file (branding + entry notice) at startup, so a
    /// deploy-per-customer instance gets its look and its notice FROM ITS DEPLOY instead of hand-run SQL.
    ///
    /// <para>
    /// SEED-ONCE WITH A VERSION BUMP. It mirrors the <c>ShowcaseSeededV1</c> / <c>CoolingOffSeededV1</c>
    /// guards in DALExtensions — same startup block, same <see cref="ISettingsService"/> write path — but
    /// keyed on an int (<see cref="MyHubSettingsModel.InstanceSeedVersion"/>) rather than a bool, because the
    /// operator re-applies the file by raising its <c>seedVersion</c>. Between bumps an admin edit made in
    /// the panel wins and survives restarts. A bump replaces the slices, hand edits included, unless the file
    /// lists a targeted change for its version (<see cref="InstanceSeedFile.SeedMigrations"/>).
    /// </para>
    /// <para>
    /// UNLIKE its neighbours this seed is NOT always non-fatal. In Production an unreadable file or a
    /// validation failure THROWS, so the container fails to start: an instance must never come up silently
    /// on default branding or with a broken notice. Elsewhere the failure is logged at Error and nothing is
    /// applied. An unset path or an absent file is the normal case for every existing box and is a no-op.
    /// </para>
    /// </summary>
    public static class InstanceSettingsSeeder
    {
        /// <summary>Configuration key holding the seed file path (env <c>InstanceSeed__Path</c>).</summary>
        public const string PathConfigKey = "InstanceSeed:Path";

        /// <summary>The file is not valid JSON, or not the expected shape.</summary>
        public const string JsonInvalidCode = "instance-seed-json-invalid";

        /// <summary>The file's <c>seedVersion</c> is missing or below 1.</summary>
        public const string VersionInvalidCode = "instance-seed-version-invalid";

        /// <summary>A <c>seedMigrations</c> entry has no branding change, or a version that is below 1, above the file's, or repeated.</summary>
        public const string MigrationInvalidCode = "instance-seed-migration-invalid";

        /// <summary>
        /// Apply the seed file at <paramref name="path"/> if its version is newer than the stored one.
        /// <paramref name="assetBaseUrl"/> is Storage:R2:PublicBaseUrl, exactly as PUT /Settings passes it to
        /// <see cref="BrandingPolicy.Validate"/>. <paramref name="failFast"/> is true in Production: a bad
        /// file then throws <see cref="InvalidOperationException"/> instead of being skipped.
        /// </summary>
        public static async Task<InstanceSeedOutcome> ApplyAsync(
            ISettingsService settingsService, string? path, string? assetBaseUrl, bool failFast, ILogger logger)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                logger.LogInformation("[startup] instance seed: {Key} not configured, skipped.", PathConfigKey);
                return InstanceSeedOutcome.NotConfigured;
            }
            if (!File.Exists(path))
            {
                logger.LogInformation("[startup] instance seed: no file at {Path}, skipped.", path);
                return InstanceSeedOutcome.FileMissing;
            }

            InstanceSeedFile? file;
            try
            {
                file = JsonSerializer.Deserialize<InstanceSeedFile>(await File.ReadAllTextAsync(path), SettingsJson.Options);
            }
            catch (JsonException ex)
            {
                // The parser message carries a line/position, never the file's content.
                return Reject(JsonInvalidCode, $"{path}: {ex.Message}", failFast, logger);
            }
            if (file == null) return Reject(JsonInvalidCode, path, failFast, logger);
            if (file.SeedVersion < 1) return Reject(VersionInvalidCode, path, failFast, logger);
            var migrations = (file.SeedMigrations ?? new List<InstanceSeedMigration>()).OrderBy(m => m.Version).ToList();
            if (migrations.Any(m => m.Branding == null || m.Version < 1 || m.Version > file.SeedVersion)
                || migrations.DistinctBy(m => m.Version).Count() != migrations.Count)
                return Reject(MigrationInvalidCode, path, failFast, logger);

            var current = settingsService.Get();
            var stored = current.InstanceSeedVersion;
            if (file.SeedVersion <= stored)
            {
                logger.LogInformation("[startup] instance seed v{FileVersion} already applied (stored v{Stored}), skipped.",
                    file.SeedVersion, stored);
                return InstanceSeedOutcome.UpToDate;
            }

            // Merge into a COPY: Get() hands out the cached instance, and a rejected file must leave the
            // in-memory settings exactly as they were.
            var merged = JsonSerializer.Deserialize<MyHubSettingsModel>(
                JsonSerializer.Serialize(current, SettingsJson.Options), SettingsJson.Options)!;
            var slices = new List<string>();
            if (stored >= 1 && migrations.Any(m => m.Version == file.SeedVersion))
            {
                var pending = migrations.Where(m => m.Version > stored).ToList();
                try
                {
                    var branding = JsonSerializer.SerializeToNode(merged.Branding, SettingsJson.Options)!.AsObject();
                    foreach (var migration in pending) MergePatch(branding, migration.Branding!);
                    merged.Branding = branding.Deserialize<BrandingModel>(SettingsJson.Options)!;
                }
                catch (JsonException ex)
                {
                    return Reject(JsonInvalidCode, $"{path}: {ex.Message}", failFast, logger);
                }
                slices.Add("targeted branding changes of v" + string.Join(", v", pending.Select(m => m.Version)));
                if (pending.Count < file.SeedVersion - stored)
                    logger.LogWarning("[startup] instance seed: no targeted change is listed for some versions between v{Stored} and v{FileVersion}; those were skipped.",
                        stored, file.SeedVersion);
            }
            else
            {
                if (file.Branding != null)
                {
                    merged.Branding = file.Branding;
                    slices.Add("branding");
                }
                if (file.EntryNotice != null)
                {
                    merged.EntryNotice = file.EntryNotice;
                    slices.Add("entryNotice");
                }
            }

            // The same rules as PUT /Settings, on the merged model.
            var invalid = BrandingPolicy.Validate(merged, assetBaseUrl) ?? EntryNoticePolicy.Validate(merged);
            if (invalid != null) return Reject(invalid, path, failFast, logger);

            // The version moves in the SAME write as the slices: never one without the other.
            merged.InstanceSeedVersion = file.SeedVersion;
            await settingsService.Update(merged);
            logger.LogInformation("[startup] instance seed v{Stored} -> v{FileVersion} applied: {Slices}.",
                stored, file.SeedVersion, slices.Count == 0 ? "no slices" : string.Join(", ", slices));
            return InstanceSeedOutcome.Applied;
        }

        // Property names must be spelled as in the settings JSON (camelCase), like the slices themselves.
        private static void MergePatch(JsonObject target, JsonObject patch)
        {
            foreach (var (name, value) in patch)
            {
                if (value is JsonObject nested && target[name] is JsonObject current) MergePatch(current, nested);
                else target[name] = value?.DeepClone();
            }
        }

        private static InstanceSeedOutcome Reject(string code, string detail, bool failFast, ILogger logger)
        {
            if (failFast)
                throw new InvalidOperationException($"Instance settings seed rejected ({code}): {detail}");
            logger.LogError("[startup] instance seed rejected ({Code}), nothing applied: {Detail}", code, detail);
            return InstanceSeedOutcome.Rejected;
        }
    }
}
