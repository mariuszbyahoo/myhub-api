using MyHub.VideoHosting.API.Helpers;
using MailKit.Security;
using Xunit;

namespace MyHub.VideoHosting.Tests
{
    // 465 is implicit TLS; forcing STARTTLS there waits for a plaintext greeting that never comes and every
    // send fails. Submission ports that start in plaintext (587, 25, 2525) must upgrade via STARTTLS.
    public class EmailServiceSocketOptionsTests
    {
        [Fact]
        public void Port465_UsesImplicitTls() =>
            Assert.Equal(SecureSocketOptions.SslOnConnect, EmailService.ResolveSocketOptions(465));

        [Theory]
        [InlineData(587)]
        [InlineData(25)]
        [InlineData(2525)]
        public void PlaintextSubmissionPorts_UseStartTls(int port) =>
            Assert.Equal(SecureSocketOptions.StartTls, EmailService.ResolveSocketOptions(port));
    }
}
