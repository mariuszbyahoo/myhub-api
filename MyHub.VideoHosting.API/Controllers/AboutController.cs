using MyHub.VideoHosting.API.Auth.AccountApi;
using MyHub.VideoHosting.Contracts.Services.About;
using MyHub.VideoHosting.DTOs.About;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using MyHub.VideoHosting.API.Auth;
using Microsoft.AspNetCore.Mvc;

namespace MyHub.VideoHosting.API.Controllers
{
    [Route("[controller]")]
    [ApiController]
    [RequireSpaOrigin]
    public class AboutController : ControllerBase
    {
        private readonly IAboutPageService _aboutPageService;

        public AboutController(IAboutPageService aboutPageService)
        {
            _aboutPageService = aboutPageService;
        }

        [HttpGet]
        public async Task<ActionResult<string>> GetAboutPageContent()
        {
            var res = await _aboutPageService.GetAboutPageContents();
            return Ok(res);
        }

        [HttpPut]
        [Authorize(AuthenticationSchemes = AuthSchemes.IdentityApplication, Roles = "admin,ADMIN,Admin")]
        public async Task<ActionResult<bool>> UpsertAboutPageContent([FromBody] AboutPageDTO newContent)
        {
            if (newContent == null) return BadRequest();
            var res = await _aboutPageService.UpsertAboutPageContents(newContent.InnerHTML);
            return Ok(res);
        }
    }
}
