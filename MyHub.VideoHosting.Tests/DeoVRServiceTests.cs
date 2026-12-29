using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyHub.VideoHosting.Contracts.Enums;
using MyHub.VideoHosting.Contracts.Infrastructure.Storage;
using MyHub.VideoHosting.Contracts.Repositories;
using MyHub.VideoHosting.DTOs.Films;
using MyHub.VideoHosting.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using static MyHub.VideoHosting.Tests.IdP.AccountDeletionServiceTests;

namespace MyHub.VideoHosting.Tests
{
    // Test backfill (batch 3): DeoVRService called directly (the DeoVR integration tests go through the endpoints).
    public class DeoVRServiceTests
    {
        private static readonly Guid FilmId = Guid.Parse("6f9619ff-8b86-d011-b42d-00c04fc964ff");
        private static readonly Guid JobId = Guid.Parse("0f8fad5b-d9cb-469f-a165-70867728950e");
        private const string Secret = "a-launch-token-secret-of-at-least-32-bytes!";

        private static Dictionary<string, string?> Config(string? dedicated = Secret, string? r2 = null, string? expiry = null,
            string? publicBase = "https://media.acme.example.com/") => new()
        {
            ["DeoVR:LaunchTokenSecret"] = dedicated,
            ["Storage:R2:PlaybackSigningSecret"] = r2,
            ["DeoVR:LaunchTokenExpirySeconds"] = expiry,
            ["Storage:R2:PublicBaseUrl"] = publicBase,
        };

        private sealed class Harness
        {
            public Recorder<IFilmsRepository> Films { get; } = Recorder<IFilmsRepository>.Create();
            public SigningProvider Playback { get; } = new();
            public DeoVRService Service { get; }

            public Harness(Dictionary<string, string?>? config = null, VideoMetadataDto? film = null)
            {
                if (film != null) Films.Returns["GetVideoMetadata"] = Task.FromResult(film);
                Service = new DeoVRService(Films.Proxy, new SingleResolver(Playback),
                    new ConfigurationBuilder().AddInMemoryCollection(config ?? Config()).Build(), NullLogger<DeoVRService>.Instance);
            }
        }

        private sealed class SigningProvider : IPlaybackUrlProvider
        {
            public List<string> Signed { get; } = new();
            public VideoFormat Format => VideoFormat.TwoD;
            public PlaybackUrl CreatePlaybackUrl(string masterPlaylistStoragePath)
            {
                Signed.Add(masterPlaylistStoragePath);
                return new PlaybackUrl("https://media.acme.example.com/" + masterPlaylistStoragePath + "?sig=x", DateTimeOffset.UtcNow.AddHours(1));
            }
        }

        private sealed class SingleResolver : IPlaybackUrlProviderResolver
        {
            private readonly IPlaybackUrlProvider _provider;
            public SingleResolver(IPlaybackUrlProvider provider) => _provider = provider;
            public IPlaybackUrlProvider Resolve(VideoFormat format) => _provider;
        }

        private static VideoMetadataDto Film(Guid? jobId = null, string blobUrl = "", string length = "00:02:05", string thumbnail = "thumb.jpg")
            => new(FilmId, "VR Film", "d", length, thumbnail, blobUrl, DateTimeOffset.UtcNow)
            { JobId = jobId ?? JobId, Is3d = false, StereoMode = "sbs", ScreenType = "flat" };

        private static long Unix(DateTimeOffset t) => t.ToUnixTimeSeconds();

        // ---------------- ctor ----------------

        [Fact]
        public void Ctor_with_a_dedicated_secret_issues_tokens_it_accepts()
        {
            var service = new Harness().Service;
            var (token, expiresAt) = service.GenerateLaunchToken(FilmId);

            Assert.True(service.ValidateLaunchToken(FilmId, token, Unix(expiresAt)));
        }

        [Fact]
        public void Ctor_without_either_secret_refuses_to_start()
        {
            var ex = Assert.Throws<InvalidOperationException>(() => new Harness(Config(dedicated: null, r2: null)));
            Assert.Contains("DeoVR:LaunchTokenSecret", ex.Message);
        }

        [Fact]
        public void Ctor_falls_back_to_the_r2_playback_signing_secret()
        {
            var (token, expiresAt) = new Harness(Config(dedicated: null, r2: Secret)).Service.GenerateLaunchToken(FilmId);

            Assert.True(new Harness(Config(dedicated: Secret)).Service.ValidateLaunchToken(FilmId, token, Unix(expiresAt)));
        }

        [Fact]
        public void Ctor_prefers_the_dedicated_secret_over_the_r2_one()
        {
            var (token, expiresAt) = new Harness(Config(dedicated: Secret, r2: "another-secret")).Service.GenerateLaunchToken(FilmId);

            Assert.False(new Harness(Config(dedicated: "another-secret")).Service.ValidateLaunchToken(FilmId, token, Unix(expiresAt)));
        }

        [Fact]
        public async Task Ctor_trims_the_trailing_slash_of_the_public_base_url()
        {
            var descriptor = await new Harness(film: Film()).Service.BuildDescriptorAsync(FilmId);

            Assert.Equal("https://media.acme.example.com/thumbnails/thumb.jpg", descriptor!.ThumbnailUrl);
        }

        // ---------------- GenerateLaunchToken (no rejection path) ----------------

        [Fact]
        public void GenerateLaunchToken_is_a_lower_case_hex_hmac_valid_for_two_hours_by_default()
        {
            var before = DateTimeOffset.UtcNow;
            var (token, expiresAt) = new Harness().Service.GenerateLaunchToken(FilmId);

            Assert.Matches("^[0-9a-f]{64}$", token);
            Assert.InRange(expiresAt, before.AddSeconds(7200), DateTimeOffset.UtcNow.AddSeconds(7200));
        }

        [Fact]
        public void GenerateLaunchToken_uses_the_configured_lifetime()
        {
            var before = DateTimeOffset.UtcNow;
            var (_, expiresAt) = new Harness(Config(expiry: "60")).Service.GenerateLaunchToken(FilmId);

            Assert.InRange(expiresAt, before.AddSeconds(60), DateTimeOffset.UtcNow.AddSeconds(60));
        }

        [Fact]
        public void GenerateLaunchToken_differs_per_film()
        {
            var service = new Harness().Service;

            Assert.NotEqual(service.GenerateLaunchToken(FilmId).token, service.GenerateLaunchToken(Guid.NewGuid()).token);
        }

        [Fact]
        public void GenerateLaunchToken_depends_on_the_secret()
            => Assert.NotEqual(new Harness(Config(dedicated: Secret)).Service.GenerateLaunchToken(FilmId).token,
                new Harness(Config(dedicated: Secret + "x")).Service.GenerateLaunchToken(FilmId).token);

        // ---------------- ValidateLaunchToken ----------------

        [Fact]
        public void ValidateLaunchToken_accepts_the_token_issued_for_the_film_and_expiry()
        {
            var service = new Harness().Service;
            var (token, expiresAt) = service.GenerateLaunchToken(FilmId);

            Assert.True(service.ValidateLaunchToken(FilmId, token, Unix(expiresAt)));
        }

        [Fact]
        public void ValidateLaunchToken_refuses_the_token_of_another_film()
        {
            var service = new Harness().Service;
            var (token, expiresAt) = service.GenerateLaunchToken(Guid.NewGuid());

            Assert.False(service.ValidateLaunchToken(FilmId, token, Unix(expiresAt)));
        }

        [Fact]
        public void ValidateLaunchToken_refuses_a_token_whose_expiry_was_pushed_later()
        {
            var service = new Harness().Service;
            var (token, expiresAt) = service.GenerateLaunchToken(FilmId);

            Assert.False(service.ValidateLaunchToken(FilmId, token, Unix(expiresAt) + 3600));
        }

        [Fact]
        public void ValidateLaunchToken_refuses_an_expired_token_even_if_it_was_genuine()
        {
            var service = new Harness(Config(expiry: "-10")).Service;
            var (token, expiresAt) = service.GenerateLaunchToken(FilmId);

            Assert.False(service.ValidateLaunchToken(FilmId, token, Unix(expiresAt)));
        }

        [Theory]
        [InlineData("")]
        [InlineData(null)]
        public void ValidateLaunchToken_refuses_an_empty_token(string? token)
            => Assert.False(new Harness().Service.ValidateLaunchToken(FilmId, token!, Unix(DateTimeOffset.UtcNow.AddHours(1))));

        [Fact]
        public void ValidateLaunchToken_refuses_a_token_of_another_length_without_throwing()
        {
            var service = new Harness().Service;
            var (token, expiresAt) = service.GenerateLaunchToken(FilmId);

            Assert.False(service.ValidateLaunchToken(FilmId, token[..10], Unix(expiresAt)));
        }

        [Fact]
        public void ValidateLaunchToken_is_case_sensitive_about_the_hex()
        {
            var service = new Harness().Service;
            var (token, expiresAt) = service.GenerateLaunchToken(FilmId);

            Assert.False(service.ValidateLaunchToken(FilmId, token.ToUpperInvariant(), Unix(expiresAt)));
        }

        [Fact]
        public void ValidateLaunchToken_still_accepts_a_token_a_second_before_its_expiry()
        {
            var service = new Harness(Config(expiry: "1")).Service;
            var (token, expiresAt) = service.GenerateLaunchToken(FilmId);

            Assert.True(service.ValidateLaunchToken(FilmId, token, Unix(expiresAt)));
        }

        [Fact]
        public void ValidateLaunchToken_accepts_a_token_issued_before_a_restart_with_the_same_secret()
        {
            var (token, expiresAt) = new Harness().Service.GenerateLaunchToken(FilmId);

            Assert.True(new Harness().Service.ValidateLaunchToken(FilmId, token, Unix(expiresAt)));
        }

        // ---------------- BuildDescriptorAsync ----------------

        [Fact]
        public async Task BuildDescriptor_points_at_the_signed_hls_master_of_the_job_and_carries_the_vr_fields()
        {
            var h = new Harness(film: Film());

            var d = (await h.Service.BuildDescriptorAsync(FilmId))!;

            Assert.Equal($"videos/{JobId}/master.m3u8", Assert.Single(h.Playback.Signed));
            Assert.Equal($"https://media.acme.example.com/videos/{JobId}/master.m3u8?sig=x", d.Path);
            Assert.Equal(d.Path, Assert.Single(Assert.Single(d.Encodings).VideoSources).Url);
            Assert.Equal(("VR Film", 125, false, "sbs", "flat"), (d.Title, d.VideoLength, d.Is3d, d.StereoMode, d.ScreenType));
        }

        [Fact]
        public async Task BuildDescriptor_for_an_unknown_film_is_null()
        {
            var h = new Harness();

            Assert.Null(await h.Service.BuildDescriptorAsync(FilmId));
            Assert.Empty(h.Playback.Signed);
        }

        [Fact]
        public async Task BuildDescriptor_for_a_film_without_a_job_or_legacy_path_is_null_and_signs_nothing()
        {
            var film = Film(jobId: Guid.Empty, blobUrl: "  ");
            var h = new Harness(film: film);

            Assert.Null(await h.Service.BuildDescriptorAsync(FilmId));
            Assert.Empty(h.Playback.Signed);
        }

        [Fact]
        public async Task BuildDescriptor_of_a_legacy_film_uses_its_trimmed_blob_url()
        {
            var film = Film(blobUrl: " videos/legacy/master.m3u8 ");
            film.JobId = null;
            var h = new Harness(film: film);

            await h.Service.BuildDescriptorAsync(FilmId);

            Assert.Equal("videos/legacy/master.m3u8", Assert.Single(h.Playback.Signed));
        }

        [Fact]
        public async Task BuildDescriptor_falls_back_to_stereoscopic_top_bottom_sphere_when_vr_fields_are_unset()
        {
            var film = Film();
            film.Is3d = null;
            film.StereoMode = " ";
            film.ScreenType = null;

            var d = (await new Harness(film: film).Service.BuildDescriptorAsync(FilmId))!;

            Assert.Equal((true, "tb", "sphere"), (d.Is3d, d.StereoMode, d.ScreenType));
        }

        [Fact]
        public async Task BuildDescriptor_reads_a_bare_number_as_seconds()
            => Assert.Equal(90, (await new Harness(film: Film(length: "90")).Service.BuildDescriptorAsync(FilmId))!.VideoLength);

        [Theory]
        [InlineData("0", 0)]
        [InlineData(" 90 ", 90)]
        [InlineData("2147483648", 0)]
        public async Task BuildDescriptor_reads_whole_seconds_at_the_bounds_and_else_zero(string length, int expected)
            => Assert.Equal(expected, (await new Harness(film: Film(length: length)).Service.BuildDescriptorAsync(FilmId))!.VideoLength);

        [Theory]
        [InlineData("not a length", 0)]
        [InlineData("", 0)]
        [InlineData("01:00:00", 3600)]
        public async Task BuildDescriptor_reads_the_length_as_a_time_span_and_else_zero(string length, int expected)
            => Assert.Equal(expected, (await new Harness(film: Film(length: length)).Service.BuildDescriptorAsync(FilmId))!.VideoLength);

        [Theory]
        [MemberData(nameof(VideoLengthRows.ColonLengths), MemberType = typeof(VideoLengthRows))]
        public async Task BuildDescriptor_reads_two_parts_as_minutes_and_seconds_and_three_parts_as_hours_minutes_and_seconds(string length, int expected)
            => Assert.Equal(expected, (await new Harness(film: Film(length: length)).Service.BuildDescriptorAsync(FilmId))!.VideoLength);

        [Fact]
        public async Task BuildDescriptor_without_a_thumbnail_has_no_thumbnail_url_and_escapes_one_that_needs_it()
        {
            Assert.Null((await new Harness(film: Film(thumbnail: "")).Service.BuildDescriptorAsync(FilmId))!.ThumbnailUrl);
            Assert.Equal("https://media.acme.example.com/thumbnails/a%20b%23.jpg",
                (await new Harness(film: Film(thumbnail: "a b#.jpg")).Service.BuildDescriptorAsync(FilmId))!.ThumbnailUrl);
        }

        [Fact]
        public async Task BuildDescriptor_derives_a_stable_non_negative_id_from_the_film_id()
        {
            var first = (await new Harness(film: Film()).Service.BuildDescriptorAsync(FilmId))!.Id;
            var second = (await new Harness(film: Film()).Service.BuildDescriptorAsync(FilmId))!.Id;

            Assert.Equal(first, second);
            Assert.True(first >= 0);
        }
    }
}
