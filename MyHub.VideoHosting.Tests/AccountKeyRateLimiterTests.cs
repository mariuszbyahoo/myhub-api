using System;
using System.Collections.Generic;
using MyHub.VideoHosting.API.Composition;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MyHub.VideoHosting.Tests
{
    // KAN-233 (RR-API-12): the per-account-key limiter the /account handlers acquire after binding the request.
    public class AccountKeyRateLimiterTests
    {
        private static AccountKeyRateLimiter Limiter(Dictionary<string, string?>? config = null) =>
            new(RateLimitingExtensions.ReadSettings(new ConfigurationBuilder().AddInMemoryCollection(config ?? new()).Build()));

        private static void Exhaust(AccountKeyRateLimiter limiter, string policy, string email)
        {
            var limit = RateLimitingExtensions.Defaults[policy].PermitLimit;
            for (var i = 0; i < limit; i++)
                Assert.True(limiter.TryAcquireForEmail(policy, email, out _), $"attempt {i + 1} of {limit} rejected");
        }

        [Fact]
        public void Email_bucket_rejects_after_the_limit_with_retry_after()
        {
            using var limiter = Limiter();
            Exhaust(limiter, RateLimitingExtensions.AccountLoginPerEmail, "a@test.local");

            Assert.False(limiter.TryAcquireForEmail(RateLimitingExtensions.AccountLoginPerEmail, "a@test.local", out var retryAfter));
            Assert.NotNull(retryAfter);
            Assert.InRange(retryAfter!.Value, 1, RateLimitingExtensions.Defaults[RateLimitingExtensions.AccountLoginPerEmail].WindowSeconds);
        }

        [Theory]
        [InlineData("A@Test.Local")]
        [InlineData("  a@test.local\t")]
        [InlineData("A@TEST.LOCAL")]
        public void Email_variants_share_one_bucket(string variant)
        {
            using var limiter = Limiter();
            Exhaust(limiter, RateLimitingExtensions.AccountRegisterPerEmail, "a@test.local");

            Assert.False(limiter.TryAcquireForEmail(RateLimitingExtensions.AccountRegisterPerEmail, variant, out _));
        }

        [Fact]
        public void Buckets_are_per_email_and_per_policy()
        {
            using var limiter = Limiter();
            Exhaust(limiter, RateLimitingExtensions.AccountEmailPerEmail, "a@test.local");

            Assert.True(limiter.TryAcquireForEmail(RateLimitingExtensions.AccountEmailPerEmail, "b@test.local", out _));
            Assert.True(limiter.TryAcquireForEmail(RateLimitingExtensions.AccountRegisterPerEmail, "a@test.local", out _));
        }

        [Fact]
        public void User_buckets_are_case_insensitive_and_separate_from_email_buckets()
        {
            using var limiter = Limiter();
            var userId = "6F9619FF-8B86-D011-B42D-00C04FC964FF";
            var limit = RateLimitingExtensions.Defaults[RateLimitingExtensions.Account2faPerUser].PermitLimit;
            for (var i = 0; i < limit; i++)
                Assert.True(limiter.TryAcquireForUser(RateLimitingExtensions.Account2faPerUser, userId, out _));

            Assert.False(limiter.TryAcquireForUser(RateLimitingExtensions.Account2faPerUser, userId.ToLowerInvariant(), out var retryAfter));
            Assert.NotNull(retryAfter);
            // An "email" equal to the user id is another key space.
            Assert.True(limiter.TryAcquireForEmail(RateLimitingExtensions.Account2faPerUser, userId, out _));
        }

        [Fact]
        public void Limits_come_from_configuration()
        {
            using var limiter = Limiter(new() { ["RateLimiting:AccountLoginPerEmail:PermitLimit"] = "1" });

            Assert.True(limiter.TryAcquireForEmail(RateLimitingExtensions.AccountLoginPerEmail, "a@test.local", out _));
            Assert.False(limiter.TryAcquireForEmail(RateLimitingExtensions.AccountLoginPerEmail, "a@test.local", out _));
        }

        [Fact]
        public void Email_key_is_a_hash_not_the_address()
        {
            var key = AccountKeyRateLimiter.EmailKey("someone@test.local");

            Assert.DoesNotContain("someone", key, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(43, key.Length); // SHA-256, base64url without padding
            Assert.Equal(key, AccountKeyRateLimiter.EmailKey(" SOMEONE@test.local "));
            Assert.Equal(AccountKeyRateLimiter.EmailKey(""), AccountKeyRateLimiter.EmailKey(null));
        }

        [Fact]
        public void Blank_user_id_is_refused()
        {
            using var limiter = Limiter();
            Assert.Throws<ArgumentException>(() => limiter.TryAcquireForUser(RateLimitingExtensions.AccountManage, "", out _));
        }
    }
}
