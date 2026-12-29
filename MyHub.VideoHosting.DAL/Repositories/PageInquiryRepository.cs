using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MyHub.VideoHosting.Contracts.Repositories;
using MyHub.VideoHosting.DAL.Contexts;
using MyHub.VideoHosting.DAL.DAOs;
using MyHub.VideoHosting.DTOs.Pages;
using Microsoft.EntityFrameworkCore;

namespace MyHub.VideoHosting.DAL.Repositories
{
    public class PageInquiryRepository : IPageInquiryRepository
    {
        private readonly AppDbContext _db;
        public PageInquiryRepository(AppDbContext db) => _db = db;

        public async Task<bool> Add(string slug, string sectionId, IReadOnlyDictionary<string, string> values, CancellationToken ct = default)
        {
            if (await PageId(slug, ct) is not { } pageId) return false;
            _db.PageInquiries.Add(new PageInquiry
            {
                PageId = pageId,
                SectionId = sectionId,
                Payload = JsonSerializer.Serialize(values),
                CreatedUtc = DateTime.UtcNow,
                Consent = true,
            });
            await _db.SaveChangesAsync(ct);
            return true;
        }

        public async Task<IReadOnlyList<InquiryDto>?> List(string slug, int? take, CancellationToken ct = default)
        {
            if (await PageId(slug, ct) is not { } pageId) return null;
            var query = _db.PageInquiries.AsNoTracking().Where(i => i.PageId == pageId).OrderByDescending(i => i.CreatedUtc).AsQueryable();
            if (take is { } n) query = query.Take(n);
            return (await query.ToListAsync(ct))
                .Select(i => new InquiryDto(i.Id, i.SectionId, i.CreatedUtc, JsonSerializer.Deserialize<Dictionary<string, string>>(i.Payload)!))
                .ToList();
        }

        private async Task<Guid?> PageId(string slug, CancellationToken ct) =>
            await _db.Pages.Where(p => p.Slug == slug).Select(p => (Guid?)p.Id).FirstOrDefaultAsync(ct);
    }
}
