using MyHub.VideoHosting.DTOs;
using MyHub.VideoHosting.DTOs.Email;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading.Tasks;

namespace MyHub.VideoHosting.Contracts.Infrastructure
{
    public interface IInvoiceService
    {
        /// <summary>
        /// Generates an invoice and uploads it to Blob storage associated with MyHub
        /// </summary>
        /// <param name="amount">Amount in smallest currency unit (example: cents)</param>
        /// <param name="currency"></param>
        /// <param name="buyerAddress"></param>
        /// <param name="merchant"></param>
        /// <returns>byte[] data for pdf file, or null when the merchant, who issues the invoice in every payment mode,
        /// has no complete company details. The reason is logged and no invoice number is used.</returns>
        Task<Attachement?> GenerateInvoicePdf(decimal amount, string currency, InvoiceAddressDto buyerAddress, MerchantDto merchant);
    }
}
