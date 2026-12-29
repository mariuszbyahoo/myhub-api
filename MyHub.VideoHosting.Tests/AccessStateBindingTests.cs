using MyHub.VideoHosting.DTOs.Films;
using System.Text.Json;
using Xunit;

namespace MyHub.VideoHosting.Tests
{
    // PUT /Films/{id}/access binds AccessState from its NAME only. These lock the wire format so a future
    // change that reintroduces numeric binding (and the silent 0-vs-1 slip it enables) fails here first.
    public class AccessStateBindingTests
    {
        // Mirror ASP.NET's request pipeline: web defaults (camelCase, case-insensitive property names).
        private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

        [Theory]
        [InlineData("Free", AccessState.Free)]
        [InlineData("Subscribe", AccessState.Subscribe)]
        [InlineData("Vod", AccessState.Vod)]
        [InlineData("SubscribeOrVod", AccessState.SubscribeOrVod)]
        public void Binds_each_valid_state_name(string name, AccessState expected)
        {
            var req = JsonSerializer.Deserialize<SetAccessRequest>($"{{\"state\":\"{name}\"}}", Web);
            Assert.NotNull(req);
            Assert.Equal(expected, req.State);
        }

        [Fact]
        public void Rejects_a_bare_integer() // the whole point of the named enum — a number must NOT bind
        {
            Assert.ThrowsAny<JsonException>(() =>
                JsonSerializer.Deserialize<SetAccessRequest>("{\"state\":0}", Web));
        }

        [Fact]
        public void Rejects_an_unknown_name()
        {
            Assert.ThrowsAny<JsonException>(() =>
                JsonSerializer.Deserialize<SetAccessRequest>("{\"state\":\"Banana\"}", Web));
        }

        [Fact]
        public void Serializes_back_to_the_name() // symmetry: never emit a number
        {
            var json = JsonSerializer.Serialize(new SetAccessRequest { State = AccessState.SubscribeOrVod }, Web);
            Assert.Contains("\"SubscribeOrVod\"", json);
        }
    }
}
