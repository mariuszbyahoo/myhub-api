using System.Collections.Concurrent;
using System.Security.Cryptography;
using MyHub.VideoHosting.Contracts.Email;
using MyHub.VideoHosting.DTOs.Email;
using Microsoft.Extensions.Logging;

namespace MyHub.VideoHosting.IntegrationTests
{
    /// <summary>KAN-235: an <see cref="IEmailService"/> that records instead of sending.</summary>
    public sealed class RecordingEmailService : IEmailService
    {
        public sealed record SentEmail(string To, string Subject, string Introduction, string Message);

        private readonly ConcurrentQueue<SentEmail> _sent = new();

        public IReadOnlyList<SentEmail> Sent => _sent.ToArray();

        /// <summary>Polls until <paramref name="predicate"/> matches at least one mail or the timeout elapses (mail is sent off the request path).</summary>
        public async Task<IReadOnlyList<SentEmail>> WaitForAsync(Func<SentEmail, bool> predicate, TimeSpan? timeout = null)
        {
            var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(10));
            while (DateTime.UtcNow < deadline)
            {
                var hits = Sent.Where(predicate).ToList();
                if (hits.Count > 0) return hits;
                await Task.Delay(50);
            }
            return Array.Empty<SentEmail>();
        }

        private Task<bool> Record(string to, string subject, string introduction, string message)
        {
            _sent.Enqueue(new SentEmail(to, subject, introduction, message));
            return Task.FromResult(true);
        }

        public Task<bool> SendEmailAsync(string recipientEmail, string subject, string introduction, string message, string websiteName)
            => Record(recipientEmail, subject, introduction, message);

        public Task<bool> SendAccountActivationEmailAsync(string recipientEmail, string subject, string introduction, string websiteUrl, string websiteName, string accountActivationLink)
            => Record(recipientEmail, subject, introduction, accountActivationLink);

        public Task<bool> SendEmailChangeLinkAsync(string recipientEmail, string subject, string introduction, string websiteName, string emailChangeLink)
            => Record(recipientEmail, subject, introduction, emailChangeLink);

        public Task<bool> SendResetPasswordLinkAsync(string recipientEmail, string subject, string introduction, string websiteName, string resetPasswordLink)
            => Record(recipientEmail, subject, introduction, resetPasswordLink);

        public Task<bool> SendInvoiceAsync(string recipientEmail, string invoiceNo, string websiteName, Attachement attachment, string? language = null)
            => Record(recipientEmail, invoiceNo, string.Empty, string.Empty);
    }

    /// <summary>KAN-235: captures every log entry (level, event id, formatted message, structured state).</summary>
    public sealed class CapturingLoggerProvider : ILoggerProvider
    {
        public sealed record Entry(string Category, LogLevel Level, EventId EventId, string Message,
            IReadOnlyDictionary<string, object?> State);

        private readonly ConcurrentQueue<Entry> _entries = new();

        public IReadOnlyList<Entry> Entries => _entries.ToArray();

        public ILogger CreateLogger(string categoryName) => new Logger(categoryName, _entries);

        public void Dispose() { }

        private sealed class Logger : ILogger
        {
            private readonly string _category;
            private readonly ConcurrentQueue<Entry> _entries;

            public Logger(string category, ConcurrentQueue<Entry> entries)
            {
                _category = category;
                _entries = entries;
            }

            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                var values = state is IEnumerable<KeyValuePair<string, object?>> pairs
                    ? pairs.ToDictionary(p => p.Key, p => p.Value)
                    : new Dictionary<string, object?>();
                _entries.Enqueue(new Entry(_category, logLevel, eventId, formatter(state, exception), values));
            }
        }
    }

    /// <summary>
    /// KAN-235: the API logs through Serilog (<c>UseSerilog</c> replaces <see cref="ILoggerFactory"/> and ignores
    /// registered <see cref="ILoggerProvider"/>s), so the capture is teed in by decorating the factory itself.
    /// </summary>
    public sealed class TeeLoggerFactory : ILoggerFactory
    {
        private readonly ILoggerFactory _inner;
        private readonly ILoggerProvider _capture;

        public TeeLoggerFactory(ILoggerFactory inner, ILoggerProvider capture)
        {
            _inner = inner;
            _capture = capture;
        }

        /// <summary>Replaces the last <see cref="ILoggerFactory"/> registration with a tee to <paramref name="capture"/>.</summary>
        public static void Install(Microsoft.Extensions.DependencyInjection.IServiceCollection services, ILoggerProvider capture)
        {
            var original = services.Last(d => d.ServiceType == typeof(ILoggerFactory));
            services.Remove(original);
            services.Add(Microsoft.Extensions.DependencyInjection.ServiceDescriptor.Singleton<ILoggerFactory>(sp =>
            {
                var inner = original.ImplementationInstance as ILoggerFactory
                    ?? (ILoggerFactory?)original.ImplementationFactory?.Invoke(sp)
                    ?? (ILoggerFactory)Microsoft.Extensions.DependencyInjection.ActivatorUtilities.CreateInstance(sp, original.ImplementationType!);
                return new TeeLoggerFactory(inner, capture);
            }));
        }

        public ILogger CreateLogger(string categoryName) => new Tee(_inner.CreateLogger(categoryName), _capture.CreateLogger(categoryName));

        public void AddProvider(ILoggerProvider provider) => _inner.AddProvider(provider);

        public void Dispose() => _inner.Dispose();

        private sealed class Tee : ILogger
        {
            private readonly ILogger _a;
            private readonly ILogger _b;
            public Tee(ILogger a, ILogger b) { _a = a; _b = b; }

            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => _a.BeginScope(state);

            public bool IsEnabled(LogLevel logLevel) => _a.IsEnabled(logLevel) || _b.IsEnabled(logLevel);

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                if (_a.IsEnabled(logLevel)) _a.Log(logLevel, eventId, state, exception, formatter);
                _b.Log(logLevel, eventId, state, exception, formatter);
            }
        }
    }

    /// <summary>
    /// RFC 6238 TOTP (HMAC-SHA1, 30 s step, 6 digits) — what an authenticator app computes from the shared key.
    /// Identity's own Rfc6238AuthenticationService / Base32 are internal, so the tests carry an independent copy;
    /// that is also the stronger check (the server is verified against the standard, not against itself).
    /// </summary>
    public static class Totp
    {
        public static string Compute(string base32Key)
        {
            var key = Base32Decode(base32Key.Replace(" ", string.Empty).ToUpperInvariant());
            var step = DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 30;
            var counter = BitConverter.GetBytes(step);
            if (BitConverter.IsLittleEndian) Array.Reverse(counter);
            var hash = HMACSHA1.HashData(key, counter);
            var offset = hash[^1] & 0x0F;
            var binary = ((hash[offset] & 0x7F) << 24) | (hash[offset + 1] << 16) | (hash[offset + 2] << 8) | hash[offset + 3];
            return (binary % 1_000_000).ToString("D6");
        }

        private static byte[] Base32Decode(string input)
        {
            const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";
            input = input.TrimEnd('=');
            var output = new List<byte>(input.Length * 5 / 8);
            int buffer = 0, bits = 0;
            foreach (var c in input)
            {
                var v = alphabet.IndexOf(c);
                if (v < 0) throw new FormatException($"invalid base32 character '{c}'");
                buffer = (buffer << 5) | v;
                bits += 5;
                if (bits >= 8)
                {
                    bits -= 8;
                    output.Add((byte)(buffer >> bits));
                }
            }
            return output.ToArray();
        }
    }
}
