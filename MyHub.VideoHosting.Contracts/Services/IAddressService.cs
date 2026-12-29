using MyHub.VideoHosting.DTOs;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace MyHub.VideoHosting.Contracts.Services
{
    public interface IAddressService
    {
        Task<InvoiceAddressDto?> GetAddress(string userId);

        /// <summary>
        /// If address.Id is Guid.Empty - adds a new address for address.UserId.
        /// Otherwise updates the row with address.Id, but only if it belongs to address.UserId.
        /// </summary>
        /// <param name="address">Address to upsert; UserId must be the acting user's id</param>
        /// <returns>Amount of entities created/updated; 0 when the id does not exist or belongs to another user</returns>
        Task<int> UpsertAddress(InvoiceAddressDto address);
    }
}
