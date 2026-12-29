using MyHub.VideoHosting.Contracts.Repositories;
using MyHub.VideoHosting.Contracts.Services.IdP;
using MyHub.VideoHosting.DAL.Contexts;
using MyHub.VideoHosting.DAL.DAOs;
using MyHub.VideoHosting.DAL.DAOs.OAuth;
using MyHub.VideoHosting.DTOs;
using MyHub.VideoHosting.DTOs.Films;
using MyHub.VideoHosting.DTOs.OAuth;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace MyHub.VideoHosting.DAL.Repositories
{
    public class UsersRepository : IUsersRepository
    {
        private readonly AppDbContext _context;
        private readonly IMyHubUserManager _userManager;

        public UsersRepository(AppDbContext context, IMyHubUserManager userManager)
        {
            _context = context;
            _userManager = userManager;
        }

        public async Task<MyHubUserDto> GetUserById(string userId)
        {
            MyHubUserDto dto;
            var loweredUserId = userId.ToLower();
            var dao = await _context.Users.Include(dao => dao.Address).Where(u => u.Id.Equals(loweredUserId)).FirstOrDefaultAsync();
            if (dao == null)
            {
                return null;
            }
            if (dao.Address == null)
            {
                dto = new MyHubUserDto(Guid.Parse(dao.Id), dao.Email, string.Empty, dao.EmailConfirmed, dao.StripeCustomerId, dao.SubscriptionStartDateUTC, dao.SubscriptionEndDateUTC, dao.HangfireJobId);
            }
            else
            {
                var addressDto = new InvoiceAddressDto(dao.Address.Id, dao.Address.FirstName, dao.Address.LastName, dao.Address.Street, dao.Address.HouseNo, dao.Address.AppartmentNo, dao.Address.PostCode, dao.Address.City, dao.Address.Country, dao.Address.UserId);
                dto = new MyHubUserDto(Guid.Parse(dao.Id), dao.Email, string.Empty, dao.EmailConfirmed, dao.StripeCustomerId, dao.SubscriptionStartDateUTC, dao.SubscriptionEndDateUTC, dao.HangfireJobId, addressDto);
            }
            dto.Role = string.Join(",", await _userManager.GetRolesAsync(dto));
            return dto;
        }

        public async Task<MyHubUserDto> GetUserByStripeCustomerId(string stripeCustomerId)
        {
            MyHubUserDto dto;
            var dao = await _context.Users.Include(dao => dao.Address).Where(u => u.StripeCustomerId.Equals(stripeCustomerId)).FirstOrDefaultAsync();
            // ⚠ BILLING-REVIEW: return null for an unknown customer instead of NRE-ing on dao.Id.
            // Callers (e.g. the one-time-purchase webhook branch) rely on null to fail loud / dead-letter
            // (buyer==null -> UnprocessableBillingEventException). Without this guard an unknown Stripe
            // customer throws a generic NRE that the consumer's general catch swallows -> paid-no-access
            // silently dropped, never dead-lettered.
            if (dao == null) return null;
            dto =  new MyHubUserDto(Guid.Parse(dao.Id), dao.Email, string.Empty, dao.EmailConfirmed, dao.StripeCustomerId, dao.SubscriptionStartDateUTC, dao.SubscriptionEndDateUTC, dao.HangfireJobId);
            if (dao.Address == null)
            {
                dto = new MyHubUserDto(Guid.Parse(dao.Id), dao.Email, string.Empty, dao.EmailConfirmed, dao.StripeCustomerId, dao.SubscriptionStartDateUTC, dao.SubscriptionEndDateUTC, dao.HangfireJobId);
            }
            else
            {
                var addressDto = new InvoiceAddressDto(dao.Address.Id, dao.Address.FirstName, dao.Address.LastName, dao.Address.Street, dao.Address.HouseNo, dao.Address.AppartmentNo, dao.Address.PostCode, dao.Address.City, dao.Address.Country, dao.Address.UserId);
                dto = new MyHubUserDto(Guid.Parse(dao.Id), dao.Email, string.Empty, dao.EmailConfirmed, dao.StripeCustomerId, dao.SubscriptionStartDateUTC, dao.SubscriptionEndDateUTC, dao.HangfireJobId, addressDto);
            }
            dto.Role = string.Join(",", await _userManager.GetRolesAsync(dto));
            return dto;
        }

        public MyHubUserDto? AssignHangfireJobIdToUser(string stripeCustomerId, string jobId)
        {
            var dao = _context.Users.Where(u => u.StripeCustomerId.Equals(stripeCustomerId)).FirstOrDefault();
            if (dao != null)
            {
                dao.HangfireJobId = jobId;
                var result = _context.SaveChanges();
                if (result > 0)
                {
                    var dto = new MyHubUserDto(Guid.Parse(dao.Id), dao.Email, string.Empty, dao.EmailConfirmed, dao.StripeCustomerId, dao.SubscriptionStartDateUTC, dao.SubscriptionEndDateUTC, dao.HangfireJobId);
                    return dto;
                }
            }
            return null;
        }

        public bool ChangeSubscriptionEndDateUTC(string customerId, DateTime endDateUtc)
        {
            var dao = _context.Users.Where(u => u.StripeCustomerId.Equals(customerId)).FirstOrDefault();
            if (dao != null)
            {
                dao.SubscriptionEndDateUTC = endDateUtc;
                var result = _context.SaveChanges();
                return result > 0;
            }
            else return false;
        }

        /// <summary>
        /// Deliberate grace period added to a subscription's end date when
        /// <see cref="ChangeSubscriptionDatesUTC"/> is called with <c>addDelayForSubscriptions = true</c>
        /// (today: only the cooling-off checkout path). It is NOT a timezone offset — the stored value is
        /// UTC. Introduced in 9b9bb2a (2023-10-02, originally 6 h, reduced to 3 h in 365e944) to cover the
        /// lag between the end of a paid period and Stripe's <c>invoice.payment_succeeded</c> for the next
        /// one, so a renewing subscriber does not lose access while the renewal webhook is in flight.
        /// Customer-visible effect: access ends this long after the paid period. Callers that compute their
        /// own access boundary (the renewal webhook, the checkout session handler) pass <c>false</c>.
        /// </summary>
        public static readonly TimeSpan SubscriptionEndGracePeriod = TimeSpan.FromHours(3);

        public bool ChangeSubscriptionDatesUTC(string customerId, DateTime startDateUtc, DateTime endDateUtc, bool addDelayForSubscriptions = true)
        {
            var dao = _context.Users.Where(u => u.StripeCustomerId.Equals(customerId)).FirstOrDefault();
            if (dao != null)
            {
                dao.SubscriptionStartDateUTC = startDateUtc;
                dao.SubscriptionEndDateUTC = addDelayForSubscriptions ? endDateUtc + SubscriptionEndGracePeriod : endDateUtc;
                var result = _context.SaveChanges();
                return result > 0;
            }
            else return false;
        }

        public bool AssignStripeCustomerId(string userId, string stripeCustomerId)
        {
            var dao = _context.Users.Where(u => u.Id.Equals(userId.ToString())).FirstOrDefault();
            if (dao == null) return false;
            dao.StripeCustomerId = stripeCustomerId;
            _context.SaveChanges();
            return true;
        }

        /// <summary>
        /// One page of the admin users list. Search (e-mail or user name, any letter case) and the role filter
        /// (<c>any</c>, empty or a role name, any letter case) run in the query, before paging, so the total pages and
        /// <see cref="UsersPaginatedResultDto.HasMore"/> describe the filtered set. Each user's roles and address come
        /// with the page in the same query; a user without a role has an empty <c>Role</c>.
        /// </summary>
        public async Task<UsersPaginatedResultDto> GetUsersPaginatedResult(string search, int pageNumber, int pageSize, string role, UsersSort sort)
        {
            IQueryable<MyHubUser> users = _context.Users.AsNoTracking();
            if (!string.IsNullOrWhiteSpace(search))
            {
                var term = search.Trim().ToLowerInvariant();
                users = users.Where(u => (u.Email != null && u.Email.ToLower().Contains(term))
                    || (u.UserName != null && u.UserName.ToLower().Contains(term)));
            }
            if (!string.IsNullOrWhiteSpace(role) && !role.Trim().Equals("any", StringComparison.OrdinalIgnoreCase))
            {
                var normalizedRole = role.Trim().ToUpperInvariant();
                users = users.Where(u => _context.UserRoles.Any(ur => ur.UserId == u.Id
                    && _context.Roles.Any(r => r.Id == ur.RoleId && r.NormalizedName == normalizedRole)));
            }
            var ordered = Ordered(users, sort);

            var total = await users.CountAsync();
            var totalPages = (int)((total + (long)pageSize - 1) / pageSize);
            var skip = (long)(pageNumber - 1) * pageSize;
            var page = skip >= total ? new List<MyHubUserDto>() : await ToDtos(ordered.Skip((int)skip).Take(pageSize));

            return new UsersPaginatedResultDto(page, pageNumber < totalPages, pageNumber, totalPages);
        }

        /// <summary>The users of <paramref name="users"/> with their addresses and roles, in one query, in its order.</summary>
        private async Task<List<MyHubUserDto>> ToDtos(IQueryable<MyHubUser> users)
        {
            var rows = await users
                .Select(u => new
                {
                    User = u,
                    u.Address,
                    Roles = _context.UserRoles.Where(ur => ur.UserId == u.Id)
                        .Join(_context.Roles, ur => ur.RoleId, r => r.Id, (ur, r) => r.Name)
                        .ToList(),
                })
                .ToListAsync();
            return rows.Select(row => ToDto(row.User, row.Address, row.Roles)).ToList();
        }

        private static MyHubUserDto ToDto(MyHubUser user, Address? address, IEnumerable<string?> roles)
        {
            var dto = new MyHubUserDto(Guid.Parse(user.Id), user.Email, string.Join(",", roles.Where(r => r != null).OrderBy(r => r, StringComparer.Ordinal)),
                user.EmailConfirmed, user.StripeCustomerId, user.SubscriptionStartDateUTC, user.SubscriptionEndDateUTC, user.HangfireJobId);
            if (address != null)
            {
                dto.Address = new InvoiceAddressDto(address.Id, address.FirstName, address.LastName, address.Street, address.HouseNo, address.AppartmentNo, address.PostCode, address.City, address.Country, address.UserId);
            }
            CopyTimestamps(user, dto);
            return dto;
        }

        /// <summary>
        /// The list order. Registration order puts unknown dates (accounts from before the column existed) last in both
        /// directions; e-mail, then id, break ties so pages do not overlap.
        /// </summary>
        private static IQueryable<MyHubUser> Ordered(IQueryable<MyHubUser> users, UsersSort sort) => sort switch
        {
            UsersSort.Email => users.OrderBy(u => u.Email).ThenBy(u => u.Id),
            UsersSort.RegisteredOldestFirst => users.OrderBy(u => u.CreatedAtUtc == null).ThenBy(u => u.CreatedAtUtc).ThenBy(u => u.Email).ThenBy(u => u.Id),
            UsersSort.RegisteredNewestFirst => users.OrderBy(u => u.CreatedAtUtc == null).ThenByDescending(u => u.CreatedAtUtc).ThenBy(u => u.Email).ThenBy(u => u.Id),
            _ => throw new ArgumentOutOfRangeException(nameof(sort), sort, "Unknown users sort."),
        };

        private static void CopyTimestamps(MyHubUser from, MyHubUserDto to)
        {
            to.CreatedAtUtc = from.CreatedAtUtc;
            to.EmailConfirmedAtUtc = from.EmailConfirmedAtUtc;
            to.LastSignInAtUtc = from.LastSignInAtUtc;
        }

        public async Task<bool> IsUserSubscriber(string userId)
        {
            var result = await _context.Users.Where(u => u.Id.ToLower() == userId.ToLower()).FirstOrDefaultAsync();

            return result != null && SubscriptionPolicy.HasActiveSubscription(
                result.SubscriptionStartDateUTC, result.SubscriptionEndDateUTC, DateTime.UtcNow);
        }

        // Admin-ness is authoritative from the store (Identity role rows), independent of the mutable,
        // subscription-conflated JWT role claim. The ContentAccessResolver uses this so admin access is
        // decided in ONE place rather than re-checked (via IsInRole) in every controller.
        public async Task<bool> IsUserAdmin(string userId)
        {
            if (string.IsNullOrWhiteSpace(userId)) return false;
            var loweredUserId = userId.ToLower();
            return await _context.UserRoles
                .Join(_context.Roles, ur => ur.RoleId, r => r.Id, (ur, r) => new { ur.UserId, r.Name, r.NormalizedName })
                .AnyAsync(x => x.UserId.ToLower() == loweredUserId
                    && (x.NormalizedName == "ADMIN" || (x.Name != null && x.Name.ToLower() == "admin")));
        }

        public async Task<SubscriptionDateRange> GetSubscriptionDates(string userId)
        {
            var result = await _context.Users.Where(u => u.Id.ToLower() == userId.ToLower()).FirstOrDefaultAsync();
            if (result == null) return null;
            // Sentinel default (never subscribed) => report NO subscription so the UI renders "no
            // subscription" instead of leaking a pre-2000 / -infinity date as if it were a real one.
            if (SubscriptionPolicy.IsSentinel(result.SubscriptionEndDateUTC)) return null;
            return new SubscriptionDateRange(result.SubscriptionStartDateUTC, result.SubscriptionEndDateUTC);
        }

        /// <summary>Every user, by e-mail then id, with address (null when there is none) and roles, in one query.</summary>
        public async Task<IList<MyHubUserDto>> GetAllUsers()
            => await ToDtos(_context.Users.AsNoTracking().OrderBy(u => u.Email).ThenBy(u => u.Id));
    }
}