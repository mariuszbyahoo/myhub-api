using System;
using System.Linq;
using System.Threading.Tasks;
using MassTransit;
using MassTransit.Testing;
using Microsoft.Extensions.DependencyInjection;
using MyHub.StripeEvents.DTOs;
using Xunit;

namespace MyHub.VideoHosting.Tests
{
    /// <summary>
    /// The two Stripe message classes moved from namespace CreativeCookies.StripeEvents.DTOs to MyHub.StripeEvents.DTOs.
    /// Their wire names must not move: the URN is in every published envelope and the exchange name is what the
    /// StripeMessageReceiver queue is bound to. An old mailbox and a new API (or the reverse) must still see each
    /// other's messages during a rolling deploy, and messages already queued must still be consumed.
    /// Pinned by [MessageUrn] and [EntityName] on the classes (MassTransit 8.3.0).
    /// </summary>
    public class StripeEventWireNamesTests
    {
        private const string OldVerified = "CreativeCookies.StripeEvents.DTOs:VerifiedStripeEvent";
        private const string OldLegacy = "CreativeCookies.StripeEvents.DTOs:StripeEventDTO";

        private static IBusControl UnstartedRabbitBus() =>
            Bus.Factory.CreateUsingRabbitMq(cfg => cfg.Host("localhost", "/", h => { h.Username("test"); h.Password("test"); }));

        // ---- positive: the old strings, exactly ----

        [Theory]
        [InlineData(typeof(VerifiedStripeEvent), "urn:message:" + OldVerified)]
        [InlineData(typeof(StripeEventDTO), "urn:message:" + OldLegacy)]
        public void Message_urn_keeps_the_pre_rename_name(Type message, string expected)
        {
            Assert.Equal(expected, MessageUrn.ForTypeString(message));
        }

        [Fact]
        public void VerifiedStripeEvent_exchange_keeps_the_pre_rename_name()
        {
            Assert.Equal(OldVerified, UnstartedRabbitBus().Topology.Message<VerifiedStripeEvent>().EntityName);
        }

        [Fact]
        public void StripeEventDTO_exchange_keeps_the_pre_rename_name()
        {
            Assert.Equal(OldLegacy, UnstartedRabbitBus().Topology.Message<StripeEventDTO>().EntityName);
        }

        // ---- negative: nothing on the wire carries the new namespace ----

        [Theory]
        [InlineData(typeof(VerifiedStripeEvent))]
        [InlineData(typeof(StripeEventDTO))]
        public void Message_urn_does_not_follow_the_clr_namespace(Type message)
        {
            Assert.DoesNotContain("MyHub", MessageUrn.ForTypeString(message));
            Assert.Equal("MyHub.StripeEvents.DTOs", message.Namespace);
        }

        [Fact]
        public void Message_exchanges_do_not_follow_the_clr_namespace()
        {
            var topology = UnstartedRabbitBus().Topology;
            Assert.DoesNotContain("MyHub", topology.Message<VerifiedStripeEvent>().EntityName);
            Assert.DoesNotContain("MyHub", topology.Message<StripeEventDTO>().EntityName);
        }

        // ---- edge ----

        [Fact]
        public void The_two_messages_keep_distinct_urns_and_exchanges()
        {
            var topology = UnstartedRabbitBus().Topology;
            Assert.NotEqual(MessageUrn.ForTypeString<VerifiedStripeEvent>(), MessageUrn.ForTypeString<StripeEventDTO>());
            Assert.NotEqual(topology.Message<VerifiedStripeEvent>().EntityName, topology.Message<StripeEventDTO>().EntityName);
        }

        [Fact]
        public async Task A_published_message_carries_the_old_urn_in_its_envelope()
        {
            await using var provider = new ServiceCollection()
                .AddMassTransitTestHarness(x => x.AddConsumer<NullConsumer>())
                .BuildServiceProvider(true);
            var harness = provider.GetRequiredService<ITestHarness>();
            await harness.Start();

            await harness.Bus.Publish(new VerifiedStripeEvent { EventId = "evt_1", Type = "ping", PayloadJson = "{}" });

            var published = harness.Published.Select<VerifiedStripeEvent>().Single();
            Assert.Contains("urn:message:" + OldVerified, published.Context.SupportedMessageTypes);
            Assert.DoesNotContain(published.Context.SupportedMessageTypes, t => t.Contains("MyHub"));
            Assert.True(await harness.Consumed.Any<VerifiedStripeEvent>());
        }

        /// <summary>
        /// Characterisation, not a wish: MassTransit builds Fault&lt;T&gt; names from T's CLR namespace, so the attributes
        /// above do not cover them. After the rename the fault exchanges and the fault URN carry MyHub. Faults are
        /// published and consumed by the API itself (StripeEventFaultConsumer), so the new build is consistent; only a
        /// fault published by an old API during the roll is skipped by the new consumer.
        /// </summary>
        [Fact]
        public void Fault_names_follow_the_clr_namespace_not_the_attributes()
        {
            var topology = UnstartedRabbitBus().Topology;
            Assert.Equal("MassTransit:Fault--MyHub.StripeEvents.DTOs:VerifiedStripeEvent--", topology.Message<Fault<VerifiedStripeEvent>>().EntityName);
            Assert.Equal("MassTransit:Fault--MyHub.StripeEvents.DTOs:StripeEventDTO--", topology.Message<Fault<StripeEventDTO>>().EntityName);
            Assert.Equal("urn:message:MassTransit:Fault[[MyHub.StripeEvents.DTOs:VerifiedStripeEvent]]", MessageUrn.ForTypeString<Fault<VerifiedStripeEvent>>());
        }

        private sealed class NullConsumer : IConsumer<VerifiedStripeEvent>
        {
            public Task Consume(ConsumeContext<VerifiedStripeEvent> context) => Task.CompletedTask;
        }
    }
}
