using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using MyHub.VideoHosting.DTOs.Pages;

namespace MyHub.VideoHosting.Contracts.Repositories
{
    /// <summary>Inquiries sent through the internal forms of a page.</summary>
    public interface IPageInquiryRepository
    {
        /// <summary>Stores a consented inquiry. False when the page no longer exists.</summary>
        Task<bool> Add(string slug, string sectionId, IReadOnlyDictionary<string, string> values, CancellationToken ct = default);

        /// <summary>Newest first. Null when the page does not exist. <paramref name="take"/> null = all.</summary>
        Task<IReadOnlyList<InquiryDto>?> List(string slug, int? take, CancellationToken ct = default);
    }
}
