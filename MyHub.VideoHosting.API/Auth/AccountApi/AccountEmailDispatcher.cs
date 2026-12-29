using MyHub.VideoHosting.Contracts.Email;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace MyHub.VideoHosting.API.Auth.AccountApi
{
    /// <summary>
    /// KAN-236 (design razor-removal §2.2 "Registration"): sends the mails of the anonymous <c>/account</c> endpoints
    /// (activation link, "already registered" notice) OFF the request path.
    /// <para>
    /// Why: the answer to <c>POST /account/register</c> / <c>resend-confirmation</c> must not depend on whether the
    /// email exists, and that includes how long it takes. Waiting for SMTP inline would make "mail sent" vs "nothing
    /// sent" measurable. It also makes a send failure invisible to the caller, as the contract requires (still 202,
    /// logged as an error).
    /// </para>
    /// </summary>
    public interface IAccountEmailDispatcher
    {
        /// <summary>
        /// Schedules <paramref name="send"/> with a fresh <see cref="IEmailService"/>. Never throws, and does not
        /// wait for the send. A <c>false</c> result or an exception is logged at Error level with <paramref name="purpose"/>
        /// (never the recipient address).
        /// </summary>
        Task DispatchAsync(string purpose, Func<IEmailService, Task<bool>> send);
    }

    /// <summary>Production <see cref="IAccountEmailDispatcher"/>: fire-and-forget on the thread pool in a new DI scope.</summary>
    public sealed class BackgroundAccountEmailDispatcher : IAccountEmailDispatcher
    {
        private readonly IServiceScopeFactory _scopes;
        private readonly ILogger<BackgroundAccountEmailDispatcher> _logger;

        public BackgroundAccountEmailDispatcher(IServiceScopeFactory scopes, ILogger<BackgroundAccountEmailDispatcher> logger)
        {
            _scopes = scopes;
            _logger = logger;
        }

        public Task DispatchAsync(string purpose, Func<IEmailService, Task<bool>> send)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    using var scope = _scopes.CreateScope();
                    var email = scope.ServiceProvider.GetRequiredService<IEmailService>();
                    if (!await send(email))
                        _logger.LogError("Account email '{Purpose}' could not be sent.", purpose);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Account email '{Purpose}' failed.", purpose);
                }
            });
            return Task.CompletedTask;
        }
    }
}
