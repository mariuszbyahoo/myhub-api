using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace MyHub.VideoHosting.Infrastructure.Stripe
{
    public class StripeSecretKeyWrapper
    {
        public string Value { get; }
        public StripeSecretKeyWrapper(string value)
        {
            Value = value;
        }
    }
}
