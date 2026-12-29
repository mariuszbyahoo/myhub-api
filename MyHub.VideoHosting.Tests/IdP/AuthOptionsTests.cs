using System;
using System.Collections.Generic;
using MyHub.VideoHosting.API.Auth;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MyHub.VideoHosting.Tests.IdP
{
    // RR-API-10 (KAN-226): Auth:* config binding, startup validation and the same-site assertion (A2).
    public class AuthOptionsTests
    {
        private static IConfiguration Cfg(Dictionary<string, string?> values)
            => new ConfigurationBuilder().AddInMemoryCollection(values).Build();

        // A valid Acme-shaped Spa deploy; each test overrides one key.
        private static Dictionary<string, string?> Spa(Action<Dictionary<string, string?>>? tweak = null)
        {
            var values = new Dictionary<string, string?>
            {
                ["ApiUrl"] = "https://api.acme.example.com",
                ["ClientUrl"] = "https://acme.example.com,https://www.acme.example.com",
                ["Auth:RegistrableDomain"] = "acme.example.com",
            };
            tweak?.Invoke(values);
            return values;
        }

        private static AuthOptions Read(Dictionary<string, string?> values, bool isDevelopment = false)
            => AuthOptions.Read(Cfg(values), isDevelopment);

        private static void AssertFailsNaming(string key, Dictionary<string, string?> values, bool isDevelopment = false)
        {
            var ex = Assert.Throws<InvalidOperationException>(() => Read(values, isDevelopment));
            Assert.Contains($"'{key}'", ex.Message);
        }

        [Fact]
        public void Only_the_registrable_domain_is_needed_besides_the_urls()
        {
            var options = Read(Spa());

            Assert.Equal("https://acme.example.com", options.SpaBaseUrl); // first ClientUrl origin
            Assert.Equal("/account/login", options.SpaLoginPath);
            Assert.Equal(10, options.LoginChallengeLifetimeMinutes);
            Assert.Equal("acme.example.com", options.RegistrableDomain);
        }

        // ---- KAN-250: the retired switches -------------------------------------------------------

        [Theory]
        [InlineData("Auth:UiMode", "Spa")]
        [InlineData("Auth:UiMode", "spa")]
        [InlineData("Auth:UiMode", "")]           // compose passes a blank value for an unset .env key
        [InlineData("Auth:AccountApi:Enabled", "true")]
        [InlineData("Auth:AccountApi:Enabled", "True")]
        [InlineData("Auth:AccountApi:Enabled", "")]
        public void Retired_switches_may_keep_their_final_value(string key, string value) => Read(Spa(v => v[key] = value));

        [Theory]
        [InlineData("Auth:UiMode", "Razor")]
        [InlineData("Auth:UiMode", "Blazor")]
        [InlineData("Auth:AccountApi:Enabled", "false")]
        [InlineData("Auth:AccountApi:Enabled", "yes")]
        public void Retired_switches_asking_for_the_razor_ui_stop_startup(string key, string value)
            => AssertFailsNaming(key, Spa(v => v[key] = value));

        [Fact]
        public void Explicit_values_are_bound()
        {
            var options = Read(Spa(v =>
            {
                v["Auth:SpaBaseUrl"] = "https://www.acme.example.com/";
                v["Auth:SpaLoginPath"] = "/signin";
                v["Auth:LoginChallengeLifetimeMinutes"] = "5";
                v["Auth:RegistrableDomain"] = "Acme.Example.com";
            }));

            Assert.Equal("https://www.acme.example.com", options.SpaBaseUrl);
            Assert.Equal("/signin", options.SpaLoginPath);
            Assert.Equal(5, options.LoginChallengeLifetimeMinutes);
            Assert.Equal("acme.example.com", options.RegistrableDomain);
        }

        [Theory]
        [InlineData("Auth:LoginChallengeLifetimeMinutes", "0")]
        [InlineData("Auth:LoginChallengeLifetimeMinutes", "ten")]
        [InlineData("Auth:SpaLoginPath", "account/login")]
        [InlineData("Auth:SpaLoginPath", "//evil.com/login")]
        public void Malformed_values_fail_naming_the_key(string key, string value)
            => AssertFailsNaming(key, Spa(v => v[key] = value));

        // ---- §2.1 startup validation -------------------------------------------------

        [Fact]
        public void Valid_spa_config_passes()
        {
            var options = Read(Spa());
            Assert.Equal("https://acme.example.com", options.SpaBaseUrl);
        }

        [Fact]
        public void Spa_base_url_must_be_in_the_client_url_cors_list()
            => AssertFailsNaming("Auth:SpaBaseUrl", Spa(v => v["Auth:SpaBaseUrl"] = "https://app.acme.example.com"));

        [Fact]
        public void Spa_base_url_must_be_present()
            => AssertFailsNaming("Auth:SpaBaseUrl", Spa(v => v["ClientUrl"] = null));

        [Fact]
        public void Spa_base_url_must_not_carry_user_info_and_the_message_does_not_echo_it()
        {
            var ex = Assert.Throws<InvalidOperationException>(() =>
                Read(Spa(v => v["Auth:SpaBaseUrl"] = "https://user:s3cretValue@acme.example.com")));
            Assert.Contains("'Auth:SpaBaseUrl'", ex.Message);
            Assert.DoesNotContain("s3cretValue", ex.Message);
        }

        // ---- same-site assertion (A2), the cases listed in §2.1 -------------------------

        [Fact]
        public void Same_site_api_subdomain_and_registrable_domain_pass()
        {
            var options = Read(Spa());
            Assert.Equal("acme.example.com", options.RegistrableDomain);
        }

        [Fact]
        public void Same_site_spa_on_a_subdomain_passes()
            => Read(Spa(v =>
            {
                v["ClientUrl"] = "https://app.acme.example.com";
                v["ApiUrl"] = "https://api.acme.example.com/";
            }));

        [Fact]
        public void Same_site_different_registrable_domain_fails()
            => AssertFailsNaming("ApiUrl", Spa(v => v["Auth:RegistrableDomain"] = "acme.example.net"));

        [Fact]
        public void Same_site_foreign_api_host_fails()
            => AssertFailsNaming("ApiUrl", Spa(v => v["ApiUrl"] = "https://api.evil.com"));

        [Fact]
        public void Same_site_suffix_lookalike_host_fails()
            => AssertFailsNaming("ApiUrl", Spa(v => v["ApiUrl"] = "https://api.notacme.example.com"));

        [Fact]
        public void Same_site_foreign_spa_host_fails()
            => AssertFailsNaming("Auth:SpaBaseUrl", Spa(v => v["ClientUrl"] = "https://acme.evil.com"));

        [Fact]
        public void Same_site_http_api_scheme_fails()
            => AssertFailsNaming("ApiUrl", Spa(v => v["ApiUrl"] = "http://api.acme.example.com"));

        [Fact]
        public void Same_site_http_spa_scheme_fails()
            => AssertFailsNaming("Auth:SpaBaseUrl", Spa(v => v["ClientUrl"] = "http://acme.example.com"));

        [Fact]
        public void Same_site_missing_registrable_domain_fails()
            => AssertFailsNaming("Auth:RegistrableDomain", Spa(v => v["Auth:RegistrableDomain"] = null));

        [Fact]
        public void Same_site_missing_api_url_fails()
            => AssertFailsNaming("ApiUrl", Spa(v => v["ApiUrl"] = null));

        [Theory]
        [InlineData("com")]
        [InlineData(".acme.example.com")]
        [InlineData("https://acme.example.com")]
        public void Same_site_registrable_domain_must_be_a_dotted_bare_domain(string domain)
            => AssertFailsNaming("Auth:RegistrableDomain", Spa(v => v["Auth:RegistrableDomain"] = domain));

        private static Dictionary<string, string?> LocalhostSpa() => Spa(v =>
        {
            v["ApiUrl"] = "https://localhost:7034";
            v["ClientUrl"] = "https://localhost:44495";
            v["Auth:RegistrableDomain"] = "localhost";
        });

        [Fact]
        public void Same_site_localhost_passes_in_development()
        {
            var options = Read(LocalhostSpa(), isDevelopment: true);
            Assert.Equal("https://localhost:44495", options.SpaBaseUrl);
        }

        [Fact]
        public void Same_site_localhost_fails_outside_development()
            => AssertFailsNaming("Auth:RegistrableDomain", LocalhostSpa(), isDevelopment: false);
    }
}
