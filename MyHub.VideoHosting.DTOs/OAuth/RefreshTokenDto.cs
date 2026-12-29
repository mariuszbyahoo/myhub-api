using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace MyHub.VideoHosting.DTOs.OAuth
{
    public class RefreshTokenDto
    {
        public Guid Id { get; set; }
        public Guid UserId { get; set; }
        public string Token { get; set; }
        public DateTime CreationDate { get; set; }
        public DateTime ExpirationDate { get; set; }

        /// <summary>
        /// Rotation family (RFC 9700 §4.14.2). A login starts a new family; every refresh issues the successor
        /// in the same family. Replaying a rotated token revokes the whole family, other families stay alive.
        /// </summary>
        public Guid FamilyId { get; set; }
        public bool IsRevoked { get; set; }

        public RefreshTokenDto(Guid id, Guid userId, string token, DateTime creationDate, DateTime expirationDate,
            Guid? familyId = null, bool isRevoked = false)
        {
            Id = id;
            UserId = userId;
            Token = token;
            CreationDate = creationDate;
            ExpirationDate = expirationDate;
            FamilyId = familyId ?? Guid.NewGuid();
            IsRevoked = isRevoked;
        }
    }
}
