using System;

namespace MyHub.VideoHosting.DAL.DAOs
{
    /// <summary>
    /// The per-instance settings SINGLETON row: exactly one row, at the fixed well-known <see cref="SingletonId"/>.
    /// <see cref="Data"/> is a jsonb column holding the serialized MyHubSettingsModel — a typed model ⇄ JSON,
    /// so adding a setting is a new model property, never a migration. The singleton invariant is enforced
    /// three ways: the fixed id + get-or-create/upsert in ISettingsService, and a DB CHECK constraint
    /// (Id = SingletonId) so no second row can ever exist.
    /// </summary>
    public class MyHubSettings
    {
        /// <summary>The one and only row id. A CHECK constraint pins every row to this value.</summary>
        public static readonly Guid SingletonId = new Guid("5e771465-0000-4000-8000-000000000001");

        public Guid Id { get; set; }

        /// <summary>jsonb — the serialized MyHubSettingsModel. Defaults to an empty object.</summary>
        public string Data { get; set; } = "{}";
    }
}
