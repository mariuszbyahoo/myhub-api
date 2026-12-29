using System;
using System.Linq;
using MyHub.VideoHosting.Domain.OAuth;
using Xunit;

namespace MyHub.VideoHosting.Tests.OAuth
{
    // AuthCodeGenerator produces the one-time authorization code handed back on /auth/authorize. It must be
    // URL-safe (base64url, no '+' '/' '=') so it survives a query-string round-trip, and have enough entropy
    // that codes never collide / can't be guessed.
    public class AuthCodeGeneratorTests
    {
        [Fact]
        public void Code_is_url_safe_base64_no_plus_slash_or_padding()
        {
            for (var i = 0; i < 50; i++)
            {
                var code = AuthCodeGenerator.GenerateAuthorizationCode();
                Assert.DoesNotContain('+', code);
                Assert.DoesNotContain('/', code);
                Assert.DoesNotContain('=', code);
                // base64url alphabet only.
                Assert.All(code, c => Assert.True(char.IsLetterOrDigit(c) || c == '-' || c == '_', $"unexpected char '{c}'"));
            }
        }

        [Fact]
        public void Code_encodes_32_bytes_of_entropy()
        {
            // 32 random bytes -> 43 base64 chars once the single '=' pad is trimmed.
            var code = AuthCodeGenerator.GenerateAuthorizationCode();
            Assert.Equal(43, code.Length);
        }

        [Fact]
        public void Codes_are_unique_across_many_generations()
        {
            var codes = Enumerable.Range(0, 1000).Select(_ => AuthCodeGenerator.GenerateAuthorizationCode()).ToList();
            Assert.Equal(codes.Count, codes.Distinct().Count());
        }
    }
}
