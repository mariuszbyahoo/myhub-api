using MyHub.VideoHosting.DAL.DAOs.OAuth;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;

namespace MyHub.VideoHosting.DAL.Contexts
{
    /// <summary>
    /// The one place that writes <see cref="MyHubUser.CreatedAtUtc"/> and <see cref="MyHubUser.EmailConfirmedAtUtc"/>.
    /// Every EF save of a user passes through it (<see cref="AppDbContext.SaveChanges(bool)"/>), so registration, the
    /// admin seeder and every confirmation path are covered without each of them knowing.
    /// <list type="bullet">
    /// <item>A new account gets <c>CreatedAtUtc = now</c>, and <c>EmailConfirmedAtUtc = now</c> only if it is created
    /// confirmed. Values the caller put on a new account are replaced.</item>
    /// <item>An existing account never gets a different <c>CreatedAtUtc</c>, including NULL (unknown) staying NULL.</item>
    /// <item>An existing account gets <c>EmailConfirmedAtUtc = now</c> only when its e-mail goes from unconfirmed to
    /// confirmed and no time is stored yet; a stored time is never changed. An older account that was already confirmed
    /// keeps NULL (unknown): nothing is invented for it.</item>
    /// </list>
    /// </summary>
    public static class UserTimestampRules
    {
        public static void Apply(ChangeTracker tracker, DateTime nowUtc)
        {
            // Called before the base save, which would detect changes itself: detect them first so a change made with
            // auto-detection off is seen here too.
            tracker.DetectChanges();

            foreach (var entry in tracker.Entries<MyHubUser>())
            {
                if (entry.State == EntityState.Added)
                {
                    entry.Entity.CreatedAtUtc = nowUtc;
                    entry.Entity.EmailConfirmedAtUtc = entry.Entity.EmailConfirmed ? nowUtc : null;
                }
                else if (entry.State == EntityState.Modified)
                {
                    Keep(entry.Property(u => u.CreatedAtUtc));

                    var confirmedAt = entry.Property(u => u.EmailConfirmedAtUtc);
                    var wasConfirmed = entry.Property(u => u.EmailConfirmed).OriginalValue;
                    if (confirmedAt.OriginalValue == null && !wasConfirmed && entry.Entity.EmailConfirmed)
                        confirmedAt.CurrentValue = nowUtc;
                    else
                        Keep(confirmedAt);
                }
            }
        }

        /// <summary>Puts the stored value back and leaves the column out of the UPDATE.</summary>
        private static void Keep(PropertyEntry<MyHubUser, DateTime?> property)
        {
            property.CurrentValue = property.OriginalValue;
            property.IsModified = false;
        }
    }
}
