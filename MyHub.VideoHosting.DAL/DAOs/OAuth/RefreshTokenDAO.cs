using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace MyHub.VideoHosting.DAL.DAOs.OAuth
{
    public class RefreshTokenDAO
    {
        public Guid Id { get; set; }
        public string Token { get; set; }
        public DateTime CreatedAt { get; set; }
        public DateTime Expires { get; set; }
        public bool IsRevoked { get; set; }
        public string UserId { get; set; }
        /// <summary>Rotation family (RFC 9700 §4.14.2): a login starts one, each refresh stays in it.</summary>
        public Guid FamilyId { get; set; }
    }
}
