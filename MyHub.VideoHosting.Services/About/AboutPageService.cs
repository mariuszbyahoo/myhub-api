using MyHub.VideoHosting.Contracts.Repositories;
using MyHub.VideoHosting.Contracts.Services.About;
using MyHub.VideoHosting.DTOs.About;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace MyHub.VideoHosting.Services.About
{
    public class AboutPageService : IAboutPageService
    {
        private readonly IAboutPageRepository _repo;

        public AboutPageService(IAboutPageRepository repo)
        {
            _repo = repo;
        }

        public async Task<AboutPageDTO> GetAboutPageContents()
        {
            var res = await _repo.GetAboutPageInnerHTML();
            return res;
        }

        public async Task<bool> UpsertAboutPageContents(string innerHtml)
        {
            var res = await _repo.UpsertAboutPageInnerHTML(innerHtml);
            return res;
        }
    }
}
