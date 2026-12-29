namespace MyHub.StripeEvents.DTOs
{
    /// <summary>
    /// Single source of truth for the RabbitMQ connection values shared by the API (consumer) and the
    /// StripeEvents mailbox (publisher). Lives in the shared message-contract project because it is the only
    /// assembly both services reference. Read once at startup so the rule lives in one place.
    ///
    /// WHY: both services used to fall back to <c>localhost</c> / <c>guest</c> / <c>guest</c> when a value was
    /// null. In Production those fallbacks are never the right answer, and the realistic failure mode is not
    /// null but EMPTY — docker compose turns an unset <c>${RABBITMQ_PASSWORD}</c> into <c>""</c>, which
    /// <c>??</c> lets straight through. In Production a missing or blank value therefore makes the service
    /// refuse to start, naming the key, instead of dialing the broker with a credential nobody configured.
    /// Same precedent as the API's <c>ADMIN_PASSWORD</c> guard.
    ///
    /// SECURITY: configured values are NEVER included in an exception message — only the key names.
    /// </summary>
    public sealed class RabbitMqConnectionSettings
    {
        public const string HostKey = "RabbitMQ:Host";
        public const string UsernameKey = "RabbitMQ:Username";
        public const string PasswordKey = "RabbitMQ:Password";

        public string Host { get; }
        public string Username { get; }
        public string Password { get; }

        private RabbitMqConnectionSettings(string host, string username, string password)
        {
            Host = host;
            Username = username;
            Password = password;
        }

        /// <summary>
        /// Reads the RabbitMQ connection values.
        ///
        /// In Production every value must be present and non-blank, otherwise this throws. Outside Production
        /// the previous behaviour is preserved verbatim: a null value falls back to
        /// <c>localhost</c> / <c>guest</c> / <c>guest</c> (no password is tracked in appsettings.Development.json; override <c>RabbitMQ:Password</c> via
        /// user-secrets or env var when the local broker does not use its stock credential).
        /// </summary>
        /// <param name="read">Configuration lookup by key, e.g. <c>key =&gt; configuration[key]</c>.</param>
        /// <param name="isProduction">
        /// <c>true</c> when the host environment is Production (<c>IHostEnvironment.IsProduction()</c>).
        /// </param>
        /// <exception cref="InvalidOperationException">
        /// Production only: one or more of the three values is missing or blank. The message names every
        /// offending key.
        /// </exception>
        public static RabbitMqConnectionSettings Read(Func<string, string?> read, bool isProduction)
        {
            if (read == null) throw new ArgumentNullException(nameof(read));

            var host = read(HostKey);
            var username = read(UsernameKey);
            var password = read(PasswordKey);

            if (!isProduction)
            {
                // Development: unchanged behaviour, no validation.
                return new RabbitMqConnectionSettings(host ?? "localhost", username ?? "guest", password ?? "guest");
            }

            var missing = new List<string>();
            if (string.IsNullOrWhiteSpace(host)) missing.Add(HostKey);
            if (string.IsNullOrWhiteSpace(username)) missing.Add(UsernameKey);
            if (string.IsNullOrWhiteSpace(password)) missing.Add(PasswordKey);

            if (missing.Count > 0)
            {
                throw new InvalidOperationException(
                    $"RabbitMQ configuration value(s) missing or blank: {string.Join(", ", missing)}. A Production " +
                    "instance refuses to start rather than dial the broker with a default or empty credential. " +
                    "Set them via the environment (RabbitMQ__Host, RabbitMQ__Username, RabbitMQ__Password) — see " +
                    "deploy/docker-compose.yml (RABBITMQ_USER, RABBITMQ_PASSWORD).");
            }

            return new RabbitMqConnectionSettings(host!, username!, password!);
        }
    }
}
