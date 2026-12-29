using ClosedXML.Excel;
using MyHub.VideoHosting.Contracts.Repositories;
using MyHub.VideoHosting.Contracts.Services;
using MyHub.VideoHosting.DTOs;
using MyHub.VideoHosting.DTOs.Films;
using MyHub.VideoHosting.DTOs.OAuth;
using Hangfire;
using Hangfire.Storage;
using Microsoft.Extensions.Logging;

namespace MyHub.VideoHosting.Services
{
    public class UsersService : IUsersService
    {
        private readonly IUsersRepository _repo;
        private readonly IBackgroundJobClient _hangfireJobClient;
        private readonly IMonitoringApi _monitoringApi;
        private readonly ILogger<UsersService> _logger;

        public UsersService(IUsersRepository repo, IBackgroundJobClient hangfireJobClient, IMonitoringApi monitoringApi, ILogger<UsersService> logger)
        {
            _repo = repo;
            _hangfireJobClient = hangfireJobClient;
            _monitoringApi = monitoringApi;
            _logger = logger;
        }

        public bool HasUserAScheduledSubscription(string hangfireJobId)
        {
            bool jobScheduledForFuture = false;

            var scheduledJobs = _monitoringApi.ScheduledJobs(0, int.MaxValue);
            var matchingJob = scheduledJobs.FirstOrDefault(j => j.Key == hangfireJobId);

            if (matchingJob.Value != null)
            {
                var enqueueAt = matchingJob.Value.EnqueueAt;
                if (enqueueAt > DateTime.UtcNow)
                {
                    jobScheduledForFuture = true;
                }
            }
            return jobScheduledForFuture;
        }

        public async Task<UsersPaginatedResultDto> GetUsersPaginatedResult(string search, int pageNumber, int pageSize, string role, UsersSort sort)
        {
            var paginatedResult = await _repo.GetUsersPaginatedResult(search, pageNumber, pageSize, role, sort);
            return paginatedResult;
        }

        public bool AssignStripeCustomerId(string userId, string stripeCustomerId)
        {
            var res = _repo.AssignStripeCustomerId(userId, stripeCustomerId);
            return res;
        }

        public async Task<bool> IsUserSubscriber(string userId)
        {
            var res = await _repo.IsUserSubscriber(userId);
            return res;
        }

        public async Task<SubscriptionDateRange> GetSubscriptionDates(string userId)
        {
            var res = await _repo.GetSubscriptionDates(userId);
            return res;
        }

        public async Task<bool> DeleteBackgroundJobForUser(string userId)
        {
            var user = await _repo.GetUserById(userId);
            if(user == null) return false;
            else
            {
                var res = _hangfireJobClient.Delete(user.HangfireJobId);
                return res;
            }
        }

        public async Task<bool> ResetSubscriptionDates(string userId)
        {
            var user = await _repo.GetUserById(userId);
            if (user == null) return false;
            var res = _repo.ChangeSubscriptionDatesUTC(user.StripeCustomerId, DateTime.UtcNow.Subtract(TimeSpan.FromHours(1)), DateTime.UtcNow.Subtract(TimeSpan.FromHours(1)), false);
            return res;
        }

        public async Task<MyHubUserDto> GetUserById(string userId)
        {
            var user = await _repo.GetUserById(userId);
            return user;
        }

        public async Task<IList<MyHubUserDto>> GetAllUsers()
        {
            var users = await _repo.GetAllUsers();
            return users;
        }

        public async Task<MemoryStream> GenerateExcelFile(IEnumerable<MyHubUserDto> users)
        {
            using var workbook = new XLWorkbook();
            var worksheet = workbook.Worksheets.Add("Users");
            worksheet.Cell("A1").Value = "Email";
            worksheet.Cell("B1").Value = "Role";
            worksheet.Cell("C1").Value = "Is Active";
            worksheet.Cell("D1").Value = "Invoice Period Start Date UTC";
            worksheet.Cell("E1").Value = "Invoice Period End Date UTC";
            worksheet.Cell("F1").Value = "Stripe Customer ID";
            worksheet.Cell("G1").Value = "Registered (UTC)";
            worksheet.Cell("H1").Value = "E-mail confirmed (UTC)";
            worksheet.Cell("I1").Value = "Last sign-in (UTC)";
            worksheet.Cell("J1").Value = "First name";
            worksheet.Cell("K1").Value = "Last name";
            worksheet.Cell("L1").Value = "Street";
            worksheet.Cell("M1").Value = "House no.";
            worksheet.Cell("N1").Value = "Apartment no.";
            worksheet.Cell("O1").Value = "Post code";
            worksheet.Cell("P1").Value = "City";
            worksheet.Cell("Q1").Value = "Country";

            int row = 2;
            foreach (var user in users)
            {
                worksheet.Cell($"A{row}").Value = user.UserEmail;
                worksheet.Cell($"B{row}").Value = user.Role;
                worksheet.Cell($"C{row}").Value = user.IsActive ? "Yes" : "No";
                // Never subscribed (SubscriptionPolicy.IsSentinel): leave the invoice period cells empty, not a 1899-12-29 date.
                if (!SubscriptionPolicy.IsSentinel(user.SubscriptionStartDateUTC)) worksheet.Cell($"D{row}").Value = user.SubscriptionStartDateUTC;
                if (!SubscriptionPolicy.IsSentinel(user.SubscriptionEndDateUTC)) worksheet.Cell($"E{row}").Value = user.SubscriptionEndDateUTC;
                worksheet.Cell($"F{row}").Value = user.StripeCustomerId;
                SetUtcDateTime(worksheet.Cell($"G{row}"), user.CreatedAtUtc);
                SetUtcDateTime(worksheet.Cell($"H{row}"), user.EmailConfirmedAtUtc);
                SetUtcDateTime(worksheet.Cell($"I{row}"), user.LastSignInAtUtc);
                // A user without an address leaves the address cells empty.
                var address = user.Address;
                if (address != null)
                {
                    worksheet.Cell($"J{row}").Value = address.FirstName;
                    worksheet.Cell($"K{row}").Value = address.LastName;
                    worksheet.Cell($"L{row}").Value = address.Street;
                    worksheet.Cell($"M{row}").Value = address.HouseNo;
                    if (address.AppartmentNo != null) worksheet.Cell($"N{row}").Value = address.AppartmentNo.Value;
                    worksheet.Cell($"O{row}").Value = address.PostCode;
                    worksheet.Cell($"P{row}").Value = address.City;
                    worksheet.Cell($"Q{row}").Value = address.Country;
                }
                row++;
            }

            var stream = new MemoryStream();
            workbook.SaveAs(stream);
            stream.Position = 0;
            return stream;
        }

        /// <summary>A date-time cell (UTC, to the second); an unknown value leaves the cell empty.</summary>
        private static void SetUtcDateTime(IXLCell cell, DateTime? utc)
        {
            if (utc == null) return;
            cell.Value = utc.Value;
            cell.Style.DateFormat.Format = "yyyy-mm-dd hh:mm:ss";
        }
    }
}
