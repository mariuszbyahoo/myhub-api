using MyHub.VideoHosting.Contracts.Repositories;
using MyHub.VideoHosting.Contracts.Services;
using MyHub.VideoHosting.DTOs;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace MyHub.VideoHosting.Services
{
    public class AddressService : IAddressService
    {
        private readonly IAddressRepository _repo;

        public AddressService(IAddressRepository repo)
        {
            _repo = repo;
        }

        public async Task<InvoiceAddressDto?> GetAddress(string userId)
        {
            return await _repo.GetAddress(userId);
        }

        public async Task<int> UpsertAddress(InvoiceAddressDto address)
        {
            // Empty id = create. A non-empty id must name a row the caller (address.UserId) owns —
            // previously any authenticated user could overwrite / reassign another user's row by
            // putting its id in the body (IDOR, KAN-147). Not found and not owned are both reported
            // as 0 so the caller can answer 404 without revealing whether the row exists.
            if (address.Id == Guid.Empty)
            {
                return await _repo.AddAddress(address);
            }

            var lookup = await _repo.GetAddress(address.Id);
            if (lookup == null || !string.Equals(lookup.UserId, address.UserId, StringComparison.OrdinalIgnoreCase))
            {
                return 0;
            }

            return await _repo.UpdateAddress(address);
        }
    }
}
