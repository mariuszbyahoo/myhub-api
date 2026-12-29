using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace MyHub.VideoHosting.Contracts.Repositories
{
    public interface IInvoiceNumsRepository
    {
        public Task<string> GetNewNumber();
    }
}
