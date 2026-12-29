using System;
using System.Linq;
using System.Threading.Tasks;
using MyHub.VideoHosting.Contracts.Repositories;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MyHub.VideoHosting.IntegrationTests
{
    /// <summary>
    /// KAN-186 on a REAL PostgreSQL: concurrent invoice-number allocations (redelivered webhooks, simultaneous
    /// renewals) must each get a distinct number, keep the <c>ddMMyyyy/N</c> format and leave no gaps in N.
    /// The in-memory provider cannot model this race, hence Testcontainers.
    /// </summary>
    [Collection("app")]
    public class InvoiceNumberConcurrencyTests
    {
        private const int Parallel = 16;
        private readonly AppFixture _app;

        public InvoiceNumberConcurrencyTests(AppFixture app) => _app = app;

        private async Task<string> AllocateInOwnScope()
        {
            using var scope = _app.NewScope();
            return await scope.ServiceProvider.GetRequiredService<IInvoiceNumsRepository>().GetNewNumber();
        }

        [Fact]
        public async Task Parallel_allocations_get_distinct_contiguous_numbers_without_exceptions()
        {
            // Task.WhenAll rethrows if any allocation threw (the old count-then-insert hit a PK violation here).
            var numbers = await Task.WhenAll(Enumerable.Range(0, Parallel).Select(_ => Task.Run(AllocateInOwnScope)));

            Assert.Equal(Parallel, numbers.Distinct().Count());

            // Group by date prefix so a run straddling UTC midnight is still judged correctly.
            foreach (var day in numbers.Select(n => n.Split('/')).GroupBy(p => p[0]))
            {
                Assert.Matches(@"^\d{8}$", day.Key);
                var suffixes = day.Select(p => int.Parse(p[1])).OrderBy(n => n).ToArray();
                // No gaps: the numbers allocated in this burst form one unbroken run.
                Assert.Equal(Enumerable.Range(suffixes[0], suffixes.Length), suffixes);
            }
        }

        [Fact]
        public async Task Sequential_allocations_increment_by_one()
        {
            var first = await AllocateInOwnScope();
            var second = await AllocateInOwnScope();

            var (d1, n1) = (first.Split('/')[0], int.Parse(first.Split('/')[1]));
            var (d2, n2) = (second.Split('/')[0], int.Parse(second.Split('/')[1]));
            if (d1 == d2) Assert.Equal(n1 + 1, n2);
            else Assert.Equal(1, n2); // crossed UTC midnight: numbering restarts
            Assert.Equal(DateTime.UtcNow.ToString("ddMMyyyy"), d2);
        }
    }
}
