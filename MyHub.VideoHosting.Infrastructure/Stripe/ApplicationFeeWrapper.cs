using MyHub.VideoHosting.Contracts.Infrastructure.Stripe;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace MyHub.VideoHosting.Infrastructure.Stripe
{
    public class ApplicationFeeWrapper 
    {
        public decimal NettApplicationFee { get; set; }

        public ApplicationFeeWrapper(decimal nettApplicationFee)
        {
            NettApplicationFee = nettApplicationFee;
        }
    }
}
