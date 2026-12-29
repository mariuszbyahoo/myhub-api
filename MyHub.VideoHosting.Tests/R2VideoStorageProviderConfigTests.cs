using MyHub.VideoHosting.Infrastructure.Storage;
using System;
using System.IO;
using System.Threading.Tasks;
using Xunit;

namespace MyHub.VideoHosting.Tests
{
    // KAN-213: a blank Storage:R2:AccountId used to crash API startup inside AmazonS3Client's constructor
    // (ServiceURL "https://.r2.cloudflarestorage.com" is rejected), despite the code calling it a harmless
    // placeholder. It is now genuinely harmless at construction (local dev boots), and every storage call
    // fails with a clear error naming the missing key. Production refuses to start (Program.cs).
    public class R2VideoStorageProviderConfigTests
    {
        private static R2Options Options(string accountId) => new()
        {
            AccountId = accountId,
            AccessKeyId = "key",
            SecretAccessKey = "secret",
            BucketName = "bucket",
        };

        [Theory]
        [InlineData("")]
        [InlineData("   ")]
        public void Blank_account_id_does_not_throw_at_construction(string accountId)
        {
            var provider = new R2VideoStorageProvider(Options(accountId));
            Assert.False(provider.IsConfigured);
        }

        [Fact]
        public async Task Blank_account_id_fails_storage_calls_with_an_error_naming_the_key()
        {
            var provider = new R2VideoStorageProvider(Options(""));

            var sync = Assert.Throws<InvalidOperationException>(
                () => provider.CreatePresignedPutUrl("videos/x/source.mp4", "video/mp4", TimeSpan.FromMinutes(5)));
            Assert.Contains("Storage:R2:AccountId", sync.Message);

            var probe = await Assert.ThrowsAsync<InvalidOperationException>(() => provider.ProbeAsync(default));
            Assert.Contains("Storage:R2:AccountId", probe.Message);

            await Assert.ThrowsAsync<InvalidOperationException>(
                () => provider.UploadAsync("videos/x/source.mp4", new MemoryStream(new byte[] { 1 }), "video/mp4"));
            await Assert.ThrowsAsync<InvalidOperationException>(() => provider.GetSignedReadUrlAsync("videos/x/master.m3u8", TimeSpan.FromMinutes(5)));
        }

        [Fact]
        public void Configured_account_id_builds_a_client_and_signs_locally()
        {
            var provider = new R2VideoStorageProvider(Options("acct123"));
            Assert.True(provider.IsConfigured);

            var url = provider.CreatePresignedPutUrl("videos/x/source.mp4", "video/mp4", TimeSpan.FromMinutes(5));
            Assert.Contains("acct123.r2.cloudflarestorage.com", url);
        }
    }
}
