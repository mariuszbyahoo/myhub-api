using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using MyHub.VideoHosting.API.Auth;
using MyHub.VideoHosting.API.Auth.AccountApi;
using MyHub.VideoHosting.API.Composition;
using MyHub.VideoHosting.Contracts.Services.IdP;
using MyHub.VideoHosting.DTOs.OAuth;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Net.Http.Headers;
using Xunit;
using static MyHub.VideoHosting.API.Auth.AccountApi.AccountManageController;
using static MyHub.VideoHosting.Tests.IdP.AccountApiFakes;

namespace MyHub.VideoHosting.Tests.IdP
{
    // KAN-239 (RR-API-17): the /account/manage/* actions at the handler level, with in-memory fakes for the Identity
    // side. The HTTP contract (session filter, CSRF, real database) is pinned in IntegrationTests/AccountManageTests.
    public class AccountManageControllerTests
    {
        private const string Password = "a-Good-passw0rd";

        // ---------------- GetProfile ----------------

        [Fact]
        public async Task GetProfile_returns_the_signed_in_users_profile()
        {
            var h = new Harness();
            h.Manage.Profile = new AccountProfileInfo("viewer@example.com", true, "+48123456789", true, false);

            var body = AssertOk<ProfileResponse>(await h.Controller.GetProfile());

            Assert.Equal(new ProfileResponse("viewer@example.com", true, "+48123456789", true, false), body);
            Assert.Equal(h.User.Id.ToString(), h.Manage.LastUserId);
        }

        [Fact]
        public async Task GetProfile_for_a_user_deleted_meanwhile_is_401_unauthorized()
        {
            var h = new Harness();
            h.Manage.Profile = null;

            AssertProblem(await h.Controller.GetProfile(), StatusCodes.Status401Unauthorized, AccountErrorCodes.Unauthorized);
        }

        [Fact]
        public async Task GetProfile_without_phone_or_password_keeps_them_null_and_false()
        {
            var h = new Harness();
            h.Manage.Profile = new AccountProfileInfo("external@example.com", false, null, false, false);

            var result = await h.Controller.GetProfile();

            Assert.Equal("{\"email\":\"external@example.com\",\"emailConfirmed\":false,\"phoneNumber\":null,\"hasPassword\":false,\"twoFactorEnabled\":false}",
                Wire(result));
        }

        [Fact]
        public async Task GetProfile_passes_a_unicode_email_through_unchanged()
        {
            var h = new Harness();
            h.Manage.Profile = new AccountProfileInfo("zażółć@przykład.pl", true, "", true, true);

            var body = AssertOk<ProfileResponse>(await h.Controller.GetProfile());

            Assert.Equal("zażółć@przykład.pl", body.Email);
            Assert.Equal("", body.PhoneNumber);
            Assert.True(body.TwoFactorEnabled);
        }

        // ---------------- UpdateProfile ----------------

        [Fact]
        public async Task UpdateProfile_with_null_phone_is_204_and_clears_it()
        {
            var h = new Harness();

            Assert.IsType<NoContentResult>(await h.Controller.UpdateProfile(new UpdateProfileRequest(null)));

            Assert.Equal(new string?[] { null }, h.Manage.PhoneNumbers);
        }

        [Fact]
        public async Task UpdateProfile_reports_each_identity_error_code_once_under_phoneNumber()
        {
            var h = new Harness();
            var error = new IdentityError { Code = "InvalidPhoneNumber" };
            h.Manage.PhoneResult = IdentityResult.Failed(error, error, new IdentityError { Code = "" });

            var problem = AssertProblem(await h.Controller.UpdateProfile(new UpdateProfileRequest("abc")),
                StatusCodes.Status400BadRequest, AccountErrorCodes.ValidationFailed);

            Assert.Equal(new[] { "phoneNumber" }, Errors(problem).Keys.ToArray());
            Assert.Equal(new[] { "InvalidPhoneNumber" }, Errors(problem)["phoneNumber"]);
        }

        // ---------------- ChangePassword ----------------

        [Fact]
        public async Task ChangePassword_forwards_the_current_refresh_token_cookie_so_this_session_survives()
        {
            var h = new Harness();
            h.Http.Request.Headers.Cookie = $"{AccountLogoutService.RefreshTokenCookie}=family-1";

            Assert.IsType<NoContentResult>(await h.Controller.ChangePassword(new ChangePasswordRequest(Password, "N3w-passw0rd!")));

            Assert.Equal(new[] { (Password, "N3w-passw0rd!", (string?)"family-1") }, h.Manage.PasswordChanges);
        }

        [Fact]
        public async Task ChangePassword_without_a_refresh_token_cookie_passes_null()
        {
            var h = new Harness();

            Assert.IsType<NoContentResult>(await h.Controller.ChangePassword(new ChangePasswordRequest(Password, "N3w-passw0rd!")));

            Assert.Null(Assert.Single(h.Manage.PasswordChanges).RefreshToken);
        }

        [Fact]
        public async Task ChangePassword_mismatch_among_other_errors_is_still_incorrect_password()
        {
            var h = new Harness();
            h.Manage.ChangePasswordResult = IdentityResult.Failed(
                new IdentityError { Code = "PasswordTooShort" },
                new IdentityErrorDescriber().PasswordMismatch());

            AssertProblem(await h.Controller.ChangePassword(new ChangePasswordRequest(Password, "x")),
                StatusCodes.Status400BadRequest, AccountErrorCodes.IncorrectPassword);
        }

        // ---------------- ChangeEmail ----------------

        [Fact]
        public async Task ChangeEmail_trims_the_new_address_before_the_token_link_and_mail()
        {
            var h = new Harness();

            var result = await h.Controller.ChangeEmail(new ChangeEmailRequest("  moved@example.com \t", Password));

            Assert.Equal(StatusCodes.Status202Accepted, Assert.IsAssignableFrom<ObjectResult>(result).StatusCode);
            var mail = Assert.Single(h.Mail.Sent);
            Assert.Equal("moved@example.com", mail.To);
            Assert.Contains("email=moved%40example.com&", mail.Link);
            Assert.EndsWith("code=" + Encode($"change-{h.User.Id}-moved@example.com"), mail.Link);
        }

        // ---------------- ConfirmEmailChange ----------------

        [Fact]
        public async Task ConfirmEmailChange_with_a_valid_link_is_200_confirmed_and_applies_the_decoded_token()
        {
            var h = new Harness();

            var body = AssertOk<StatusResponse>(await h.Controller.ConfirmEmailChange(
                new ConfirmEmailChangeRequest("u-1", "new@example.com", Encode("token+/="))));

            Assert.Equal(Confirmed, body.Status);
            Assert.Equal(new[] { ("u-1", "new@example.com", "token+/=") }, h.Manage.EmailChanges);
        }

        [Fact]
        public async Task ConfirmEmailChange_trims_user_id_email_and_code()
        {
            var h = new Harness();

            AssertOk<StatusResponse>(await h.Controller.ConfirmEmailChange(
                new ConfirmEmailChangeRequest(" u-1 ", " new@example.com ", " " + Encode("tok") + " ")));

            Assert.Equal(new[] { ("u-1", "new@example.com", "tok") }, h.Manage.EmailChanges);
        }

        [Fact]
        public async Task ConfirmEmailChange_with_a_rejected_token_is_400_invalid_or_expired_link()
        {
            var h = new Harness();
            h.Manage.ConfirmEmailChangeResult = IdentityResult.Failed(new IdentityErrorDescriber().InvalidToken());

            AssertProblem(await h.Controller.ConfirmEmailChange(new ConfirmEmailChangeRequest("u-1", "new@example.com", Encode("old"))),
                StatusCodes.Status400BadRequest, AccountErrorCodes.InvalidOrExpiredLink);
        }

        [Fact]
        public async Task ConfirmEmailChange_with_an_empty_code_hands_an_empty_token_to_identity()
        {
            var h = new Harness();
            h.Manage.ConfirmEmailChangeResult = IdentityResult.Failed(new IdentityErrorDescriber().InvalidToken());

            AssertProblem(await h.Controller.ConfirmEmailChange(new ConfirmEmailChangeRequest("u-1", "new@example.com", "")),
                StatusCodes.Status400BadRequest, AccountErrorCodes.InvalidOrExpiredLink);
            Assert.Equal("", Assert.Single(h.Manage.EmailChanges).Token);
        }

        // ---------------- SendVerificationEmail ----------------

        [Fact]
        public async Task SendVerificationEmail_for_a_user_deleted_meanwhile_is_401_and_sends_nothing()
        {
            var h = new Harness();
            h.Users.Remove(h.User);

            AssertProblem(await h.Controller.SendVerificationEmail(), StatusCodes.Status401Unauthorized, AccountErrorCodes.Unauthorized);
            Assert.Empty(h.Mail.Sent);
        }

        [Fact]
        public async Task SendVerificationEmail_for_a_confirmed_address_is_the_same_202_and_sends_nothing()
        {
            var h = new Harness(confirmed: true);

            var result = await h.Controller.SendVerificationEmail();

            Assert.Equal(StatusCodes.Status202Accepted, Assert.IsAssignableFrom<ObjectResult>(result).StatusCode);
            Assert.Equal("{\"status\":\"check_email\"}", Wire(result));
            Assert.Empty(h.Mail.Sent);
        }

        [Fact]
        public async Task SendVerificationEmail_without_website_settings_falls_back_to_MyHub_and_an_empty_url()
        {
            var h = new Harness(confirmed: false, websiteName: null, clientUrl: null);

            await h.Controller.SendVerificationEmail();

            var mail = Assert.Single(h.Mail.Sent);
            Assert.Equal("ConfirmYourAccountAt MyHub", mail.Subject);
            Assert.Equal("RegisterMailSubject MyHub: ", mail.Introduction);
            Assert.Contains("/account/confirm-email?userId=" + h.User.Id, mail.Link);
        }

        // ---------------- GetTwoFactor ----------------

        [Fact]
        public async Task GetTwoFactor_returns_the_2fa_state()
        {
            var h = new Harness();
            h.Manage.TwoFactor = new AccountTwoFactorInfo(true, 7, true);

            Assert.Equal(new TwoFactorResponse(true, 7, true), AssertOk<TwoFactorResponse>(await h.Controller.GetTwoFactor()));
        }

        [Fact]
        public async Task GetTwoFactor_with_no_recovery_codes_left_reports_zero()
        {
            var h = new Harness();
            h.Manage.TwoFactor = new AccountTwoFactorInfo(true, 0, false);

            Assert.Equal(0, AssertOk<TwoFactorResponse>(await h.Controller.GetTwoFactor()).RecoveryCodesLeft);
        }

        [Fact]
        public async Task GetTwoFactor_disabled_but_browser_remembered_is_reported_as_is()
        {
            var h = new Harness();
            h.Manage.TwoFactor = new AccountTwoFactorInfo(false, 0, true);

            Assert.Equal("{\"enabled\":false,\"recoveryCodesLeft\":0,\"browserRemembered\":true}", Wire(await h.Controller.GetTwoFactor()));
        }

        // ---------------- Authenticator ----------------

        [Fact]
        public async Task Authenticator_returns_the_key_and_uri_issued_under_the_website_name()
        {
            var h = new Harness(websiteName: "Acme Video");

            var body = AssertOk<AuthenticatorResponse>(await h.Controller.Authenticator());

            Assert.Equal(new AuthenticatorResponse("abcd efgh", "otpauth://totp/Acme%20Video"), body);
            Assert.Equal(new[] { "Acme Video" }, h.Manage.Issuers);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("   ")]
        public async Task Authenticator_without_a_website_name_uses_the_MyHub_issuer(string? websiteName)
        {
            var h = new Harness(websiteName: websiteName);

            AssertOk<AuthenticatorResponse>(await h.Controller.Authenticator());

            Assert.Equal(new[] { "MyHub" }, h.Manage.Issuers);
        }

        // ---------------- VerifyAuthenticator ----------------

        [Fact]
        public async Task VerifyAuthenticator_with_a_wrong_code_is_400_invalid_two_factor_code()
        {
            var h = new Harness();
            h.Manage.Verification = new AuthenticatorVerification(false, null);

            AssertProblem(await h.Controller.VerifyAuthenticator(new VerifyAuthenticatorRequest("000000")),
                StatusCodes.Status400BadRequest, AccountErrorCodes.InvalidTwoFactorCode);
        }

        [Fact]
        public async Task VerifyAuthenticator_when_codes_already_exist_returns_null_recovery_codes()
        {
            var h = new Harness();
            h.Manage.Verification = new AuthenticatorVerification(true, null);

            var result = await h.Controller.VerifyAuthenticator(new VerifyAuthenticatorRequest("123456"));

            Assert.Equal("{\"recoveryCodes\":null}", Wire(result));
        }

        [Fact]
        public async Task VerifyAuthenticator_at_the_per_user_limit_is_429_and_the_code_is_not_checked()
        {
            var h = new Harness(managePermitLimit: 1);
            h.Manage.Verification = new AuthenticatorVerification(false, null);

            AssertProblem(await h.Controller.VerifyAuthenticator(new VerifyAuthenticatorRequest("000000")),
                StatusCodes.Status400BadRequest, AccountErrorCodes.InvalidTwoFactorCode);
            AssertRateLimited(await h.Controller.VerifyAuthenticator(new VerifyAuthenticatorRequest("123456")));

            Assert.Equal(new[] { "000000" }, h.Manage.VerifiedCodes);
        }

        // ---------------- DisableTwoFactor ----------------

        [Fact]
        public async Task DisableTwoFactor_with_the_right_password_is_204_and_disables_2fa()
        {
            var h = new Harness();

            Assert.IsType<NoContentResult>(await h.Controller.DisableTwoFactor(new CurrentPasswordRequest(Password)));

            Assert.Equal(1, h.Manage.DisableCalls);
        }

        [Fact]
        public async Task DisableTwoFactor_at_the_per_user_limit_is_429_before_the_password_is_checked()
        {
            var h = new Harness(managePermitLimit: 2);

            await h.Controller.DisableTwoFactor(new CurrentPasswordRequest(Password));
            await h.Controller.DisableTwoFactor(new CurrentPasswordRequest(Password));
            AssertRateLimited(await h.Controller.DisableTwoFactor(new CurrentPasswordRequest(Password)));

            Assert.Equal(2, h.Manage.PasswordChecks.Count);
            Assert.Equal(2, h.Manage.DisableCalls);
        }

        [Fact]
        public async Task DisableTwoFactor_checks_the_password_verbatim_with_the_client_ip()
        {
            var h = new Harness();
            h.Manage.CorrectPassword = "  hasło ✓ ";
            h.Http.Connection.RemoteIpAddress = IPAddress.Parse("203.0.113.7");

            Assert.IsType<NoContentResult>(await h.Controller.DisableTwoFactor(new CurrentPasswordRequest("  hasło ✓ ")));

            Assert.Equal(new[] { ("  hasło ✓ ", (string?)"203.0.113.7") }, h.Manage.PasswordChecks);
        }

        // ---------------- ResetAuthenticator ----------------

        [Fact]
        public async Task ResetAuthenticator_with_a_wrong_password_is_400_incorrect_password_and_keeps_the_key()
        {
            var h = new Harness();

            AssertProblem(await h.Controller.ResetAuthenticator(new CurrentPasswordRequest("wrong")),
                StatusCodes.Status400BadRequest, AccountErrorCodes.IncorrectPassword);
            Assert.Equal(0, h.Manage.ResetCalls);
        }

        [Fact]
        public async Task ResetAuthenticator_with_a_null_password_checks_an_empty_one_and_is_refused()
        {
            var h = new Harness();

            AssertProblem(await h.Controller.ResetAuthenticator(new CurrentPasswordRequest(null)),
                StatusCodes.Status400BadRequest, AccountErrorCodes.IncorrectPassword);
            Assert.Equal("", Assert.Single(h.Manage.PasswordChecks).Password);
            Assert.Equal(0, h.Manage.ResetCalls);
        }

        [Fact]
        public async Task ResetAuthenticator_at_the_per_user_limit_is_429_and_does_not_reset()
        {
            var h = new Harness(managePermitLimit: 1);

            Assert.IsType<NoContentResult>(await h.Controller.ResetAuthenticator(new CurrentPasswordRequest(Password)));
            AssertRateLimited(await h.Controller.ResetAuthenticator(new CurrentPasswordRequest(Password)));

            Assert.Equal(1, h.Manage.ResetCalls);
        }

        // ---------------- RegenerateRecoveryCodes ----------------

        [Fact]
        public async Task RegenerateRecoveryCodes_with_an_empty_set_returns_an_empty_array()
        {
            var h = new Harness();
            h.Manage.RecoveryCodes = Array.Empty<string>();

            Assert.Equal("{\"recoveryCodes\":[]}", Wire(await h.Controller.RegenerateRecoveryCodes(new CurrentPasswordRequest(Password))));
        }

        [Fact]
        public async Task RegenerateRecoveryCodes_at_the_per_user_limit_is_429_and_generates_nothing()
        {
            var h = new Harness(managePermitLimit: 1);
            h.Manage.RecoveryCodes = new[] { "a1", "b2" };

            AssertOk<RecoveryCodesResponse>(await h.Controller.RegenerateRecoveryCodes(new CurrentPasswordRequest(Password)));
            AssertRateLimited(await h.Controller.RegenerateRecoveryCodes(new CurrentPasswordRequest(Password)));

            Assert.Equal(1, h.Manage.RegenerateCalls);
        }

        // ---------------- ForgetBrowser ----------------

        [Fact]
        public async Task ForgetBrowser_is_204_and_deletes_the_remembered_browser()
        {
            var h = new Harness();

            Assert.IsType<NoContentResult>(await h.Controller.ForgetBrowser());

            Assert.Equal(1, h.Manage.ForgetCalls);
        }

        [Fact]
        public async Task ForgetBrowser_does_not_report_success_when_the_cookie_cannot_be_deleted()
        {
            var h = new Harness();
            h.Manage.ForgetThrows = true;

            await Assert.ThrowsAsync<InvalidOperationException>(() => h.Controller.ForgetBrowser());
        }

        [Fact]
        public async Task ForgetBrowser_twice_is_204_both_times()
        {
            var h = new Harness();

            Assert.IsType<NoContentResult>(await h.Controller.ForgetBrowser());
            Assert.IsType<NoContentResult>(await h.Controller.ForgetBrowser());

            Assert.Equal(2, h.Manage.ForgetCalls);
        }

        [Fact]
        public async Task ForgetBrowser_is_204_after_the_step_up_limit_is_used_up()
        {
            var h = new Harness(managePermitLimit: 1);
            await h.Controller.DisableTwoFactor(new CurrentPasswordRequest(Password));

            Assert.IsType<NoContentResult>(await h.Controller.ForgetBrowser());
            Assert.Equal(1, h.Manage.ForgetCalls);
        }

        [Fact]
        public async Task ForgetBrowser_takes_no_rate_limit_permit()
        {
            var h = new Harness(managePermitLimit: 1);

            await h.Controller.ForgetBrowser();
            await h.Controller.ForgetBrowser();

            // The single step-up permit is still there.
            Assert.IsType<NoContentResult>(await h.Controller.DisableTwoFactor(new CurrentPasswordRequest(Password)));
        }

        // ---------------- DownloadPersonalData ----------------

        [Fact]
        public async Task DownloadPersonalData_with_no_data_is_an_empty_json_object()
        {
            var h = new Harness();
            h.Users.PersonalData[h.User.Id] = new Dictionary<string, string>();

            var file = Assert.IsType<FileContentResult>(await h.Controller.DownloadPersonalData(new CurrentPasswordRequest(Password)));

            Assert.Equal("{}", Encoding.UTF8.GetString(file.FileContents));
            Assert.Equal("attachment; filename=PersonalData.json", h.Http.Response.Headers[HeaderNames.ContentDisposition].ToString());
        }

        [Fact]
        public async Task DownloadPersonalData_round_trips_unicode_values()
        {
            var h = new Harness();
            h.Users.PersonalData[h.User.Id] = new Dictionary<string, string> { ["Name"] = "Zażółć gęślą jaźń 🎬" };

            var file = Assert.IsType<FileContentResult>(await h.Controller.DownloadPersonalData(new CurrentPasswordRequest(Password)));

            Assert.Equal("application/json", file.ContentType);
            Assert.Equal("Zażółć gęślą jaźń 🎬", JsonSerializer.Deserialize<Dictionary<string, string>>(file.FileContents)!["Name"]);
        }

        // ---------------- Delete ----------------

        [Fact]
        public async Task Delete_removes_the_account_before_signing_out()
        {
            var h = new Harness();

            Assert.IsType<NoContentResult>(await h.Controller.Delete(new CurrentPasswordRequest(Password)));

            Assert.Equal(new[] { "delete " + h.User.Id, "logout" }, h.Order);
        }

        [Fact]
        public async Task Delete_at_the_per_user_limit_is_429_and_deletes_nothing()
        {
            var h = new Harness(managePermitLimit: 1);

            await h.Controller.Delete(new CurrentPasswordRequest("wrong"));
            AssertRateLimited(await h.Controller.Delete(new CurrentPasswordRequest(Password)));

            Assert.Empty(h.Order);
        }

        // ================= scaffolding =================

        private sealed class Harness
        {
            public FakeAccountUsers Users { get; } = new();
            public FakeManage Manage { get; } = new();
            public InlineAccountMail Mail { get; } = new();
            public List<string> Order { get; } = new();
            public MyHubUserDto User { get; }
            public DefaultHttpContext Http { get; }
            public AccountManageController Controller { get; }

            public Harness(bool confirmed = true, string? websiteName = "MyHub", string? clientUrl = "https://example.test",
                int managePermitLimit = 100)
            {
                User = Users.Seed("viewer@example.com", confirmed);
                Manage.CorrectPassword = Password;
                var logout = new RecordingLogout { Log = Order };
                var services = new ServiceCollection().AddLogging().AddMvcCore().Services.BuildServiceProvider();
                Http = new DefaultHttpContext { RequestServices = services };
                Http.Items[RequireAccountSessionAttribute.UserIdItemKey] = User.Id.ToString();

                Controller = new AccountManageController(
                    Manage,
                    Users,
                    new RecordingDeletion(Order),
                    logout,
                    AccountLinkBuilderTests.Builder(),
                    Mail,
                    Limiter(RateLimitingExtensions.AccountManage, managePermitLimit),
                    new KeyLocalizer<AccountManageController>(),
                    Config(websiteName, clientUrl),
                    NullLogger<AccountManageController>.Instance)
                {
                    ControllerContext = new ControllerContext { HttpContext = Http },
                };
            }
        }

        private sealed class RecordingDeletion : IAccountDeletionService
        {
            private readonly List<string> _order;
            public RecordingDeletion(List<string> order) => _order = order;

            public Task DeleteAsync(MyHubUserDto user)
            {
                _order.Add("delete " + user.Id);
                return Task.CompletedTask;
            }
        }

        private sealed class FakeManage : IAccountManageService
        {
            public string CorrectPassword { get; set; } = "";
            public string? LastUserId { get; private set; }
            public AccountProfileInfo? Profile { get; set; } = new("viewer@example.com", true, null, true, false);
            public IdentityResult PhoneResult { get; set; } = IdentityResult.Success;
            public IdentityResult ChangePasswordResult { get; set; } = IdentityResult.Success;
            public IdentityResult ConfirmEmailChangeResult { get; set; } = IdentityResult.Success;
            public AccountTwoFactorInfo TwoFactor { get; set; } = new(false, 0, false);
            public AuthenticatorVerification Verification { get; set; } = new(true, new[] { "r1" });
            public IReadOnlyList<string>? RecoveryCodes { get; set; } = new[] { "r1" };
            public bool ForgetThrows { get; set; }

            public List<string?> PhoneNumbers { get; } = new();
            public List<(string Password, string? Ip)> PasswordChecks { get; } = new();
            public List<(string Current, string New, string? RefreshToken)> PasswordChanges { get; } = new();
            public List<(string UserId, string Email, string Token)> EmailChanges { get; } = new();
            public List<string> Issuers { get; } = new();
            public List<string> VerifiedCodes { get; } = new();
            public int DisableCalls { get; private set; }
            public int ResetCalls { get; private set; }
            public int RegenerateCalls { get; private set; }
            public int ForgetCalls { get; private set; }

            public Task<string?> GetSignedInUserIdAsync() => throw new NotImplementedException();

            public Task<AccountProfileInfo?> GetProfileAsync(string userId)
            {
                LastUserId = userId;
                return Task.FromResult(Profile);
            }

            public Task<IdentityResult> SetPhoneNumberAsync(string userId, string? phoneNumber)
            {
                PhoneNumbers.Add(phoneNumber);
                return Task.FromResult(PhoneResult);
            }

            public Task<bool> VerifyCurrentPasswordAsync(string userId, string password, string? clientIp)
            {
                PasswordChecks.Add((password, clientIp));
                return Task.FromResult(password == CorrectPassword);
            }

            public Task<IdentityResult> ChangePasswordAsync(string userId, string currentPassword, string newPassword, string? currentRefreshToken)
            {
                PasswordChanges.Add((currentPassword, newPassword, currentRefreshToken));
                return Task.FromResult(ChangePasswordResult);
            }

            public Task<AccountTwoFactorInfo> GetTwoFactorAsync(string userId) => Task.FromResult(TwoFactor);

            public Task<AuthenticatorSetupInfo> GetOrCreateAuthenticatorAsync(string userId, string issuer)
            {
                Issuers.Add(issuer);
                return Task.FromResult(new AuthenticatorSetupInfo("abcd efgh", "otpauth://totp/" + Uri.EscapeDataString(issuer)));
            }

            public Task<AuthenticatorVerification> VerifyAuthenticatorAsync(string userId, string code)
            {
                VerifiedCodes.Add(code);
                return Task.FromResult(Verification);
            }

            public Task DisableTwoFactorAsync(string userId)
            {
                DisableCalls++;
                return Task.CompletedTask;
            }

            public Task ResetAuthenticatorAsync(string userId)
            {
                ResetCalls++;
                return Task.CompletedTask;
            }

            public Task<IReadOnlyList<string>?> RegenerateRecoveryCodesAsync(string userId)
            {
                RegenerateCalls++;
                return Task.FromResult(RecoveryCodes);
            }

            public Task ForgetBrowserAsync()
            {
                if (ForgetThrows) throw new InvalidOperationException("cookie store unavailable");
                ForgetCalls++;
                return Task.CompletedTask;
            }

            public Task<IdentityResult> ConfirmEmailChangeAsync(string userId, string newEmail, string token)
            {
                EmailChanges.Add((userId, newEmail, token));
                return Task.FromResult(ConfirmEmailChangeResult);
            }
        }
    }
}
