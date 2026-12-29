using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Localization;
using Newtonsoft.Json;
using System.Globalization;

namespace MyHub.VideoHosting.API.Utils.JsonStringLocalizer
{
    public class JsonStringLocalizer : IStringLocalizer
    {
        /// <summary>
        /// Culture used when the requested one (and its parents) have no resource file.
        /// Must stay in sync with DefaultRequestCulture in Program.cs.
        /// </summary>
        private const string FallbackCulture = "en-US";

        private readonly IDistributedCache _cache;
        private readonly JsonSerializer _serializer = new JsonSerializer();
        public JsonStringLocalizer(IDistributedCache cache)
        {
            _cache = cache;
        }
        public LocalizedString this[string name]
        {
            get
            {
                string value = GetString(name);
                return new LocalizedString(name, value ?? name, value == null);
            }
        }
        public LocalizedString this[string name, params object[] arguments]
        {
            get
            {
                var actualValue = this[name];
                return !actualValue.ResourceNotFound
                    ? new LocalizedString(name, string.Format(actualValue.Value, arguments), false)
                    : actualValue;
            }
        }
        public IEnumerable<LocalizedString> GetAllStrings(bool includeParentCultures)
        {
            string filePath = ResolveResourceFilePath(CultureInfo.CurrentUICulture);
            if (filePath == null) yield break;
            using (var str = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var sReader = new StreamReader(str))
            using (var reader = new JsonTextReader(sReader))
            {
                while (reader.Read())
                {
                    if (reader.TokenType != JsonToken.PropertyName)
                        continue;
                    string key = (string)reader.Value;
                    reader.Read();
                    string value = _serializer.Deserialize<string>(reader);
                    yield return new LocalizedString(key, value, false);
                }
            }
        }
        private string GetString(string key)
        {
            string fullFilePath = ResolveResourceFilePath(CultureInfo.CurrentUICulture);
            // No resource file at all: hand back null so the indexer surfaces the key itself with
            // ResourceNotFound=true, per the IStringLocalizer contract. Previously this threw, which
            // turned a missing/misdeployed Resources folder into a 500 on every localized page.
            if (fullFilePath == null) return default;

            // Key the cache on the RESOLVED file, not the requested culture, so cultures that fall
            // back to the same file share entries instead of caching duplicates under each name.
            string cacheKey = $"locale_{Path.GetFileNameWithoutExtension(fullFilePath)}_{key}";
            string cacheValue = _cache.GetString(cacheKey);
            if (!string.IsNullOrEmpty(cacheValue)) return cacheValue;
            string result = GetValueFromJSON(key, fullFilePath);
            if (!string.IsNullOrEmpty(result)) _cache.SetString(cacheKey, result);
            return result;
        }

        /// <summary>
        /// Maps a culture onto Resources/{culture}.json, walking parent cultures ("en-GB" -> "en")
        /// and finally <see cref="FallbackCulture"/>. Returns null when nothing on disk matches.
        /// </summary>
        private static string ResolveResourceFilePath(CultureInfo culture)
        {
            for (var c = culture; c != null && !string.IsNullOrEmpty(c.Name); c = c.Parent)
            {
                string candidate = Path.GetFullPath($"Resources/{c.Name}.json");
                if (File.Exists(candidate)) return candidate;
            }
            string fallback = Path.GetFullPath($"Resources/{FallbackCulture}.json");
            return File.Exists(fallback) ? fallback : null;
        }
        private string GetValueFromJSON(string propertyName, string filePath)
        {
            if (propertyName == null) return default;
            if (filePath == null) return default;
            using (var str = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var sReader = new StreamReader(str))
            using (var reader = new JsonTextReader(sReader))
            {
                while (reader.Read())
                {
                    if (reader.TokenType == JsonToken.PropertyName && (string)reader.Value == propertyName)
                    {
                        reader.Read();
                        return _serializer.Deserialize<string>(reader);
                    }
                }
                return default;
            }
        }
    }
}
