using MyHub.VideoHosting.Contracts.Infrastructure;
using MyHub.VideoHosting.Contracts.Repositories;
using MyHub.VideoHosting.Contracts.Services;
using MyHub.VideoHosting.DTOs;
using MyHub.VideoHosting.DTOs.Email;
using Microsoft.Extensions.Logging;
using PdfSharp.Drawing;
using PdfSharp.Fonts;
using PdfSharp.Pdf;
using PdfSharp.Snippets.Drawing;

namespace MyHub.VideoHosting.Infrastructure
{
    public class InvoiceService : IInvoiceService
    {
        private readonly IInvoiceNumsRepository _invoiceNumsRepository;
        private readonly ILogger<IInvoiceService> _logger;

        public InvoiceService(IInvoiceNumsRepository invoiceNumsRepo, ILogger<IInvoiceService> logger)
        {
            _invoiceNumsRepository = invoiceNumsRepo;
            _logger = logger;
        }

        /// <summary>
        /// The "Wystawione przez" block: the instance's own company, in every payment mode (Connect included).
        /// </summary>
        internal static string[] IssuerLines(MerchantDto merchant) => new[]
            {
                merchant.CompanyName,
                $"{merchant.Street} {merchant.HouseNo}" + (merchant.AppartmentNo != null ? $" lok. {merchant.AppartmentNo}" : ""),
                $"{merchant.PostCode} {merchant.City}",
                merchant.Country,
                $"NIP {merchant.CompanyTaxId}",
            };

        private static string[] MissingIssuerDetails(MerchantDto merchant) => new[]
            {
                (nameof(merchant.CompanyName), merchant.CompanyName),
                (nameof(merchant.CompanyTaxId), merchant.CompanyTaxId),
                (nameof(merchant.Street), merchant.Street),
                (nameof(merchant.HouseNo), merchant.HouseNo),
                (nameof(merchant.PostCode), merchant.PostCode),
                (nameof(merchant.City), merchant.City),
                (nameof(merchant.Country), merchant.Country),
            }.Where(detail => string.IsNullOrWhiteSpace(detail.Item2)).Select(detail => detail.Item1).ToArray();

        public async Task<Attachement?> GenerateInvoicePdf(decimal amount, string currency, InvoiceAddressDto buyerAddress, MerchantDto merchant)
        {
            var missing = MissingIssuerDetails(merchant);
            if (missing.Length > 0)
            {
                _logger.LogError("Merchant details are incomplete ({MissingFields}), aborting invoice generation. Fill them in the admin panel", string.Join(", ", missing));
                return null;
            }

            _logger.LogInformation($"Starting invoice generation to: {buyerAddress.FirstName} {buyerAddress.LastName}");
            decimal nettAmount;
            string vatRate;
            var invoiceNumber = await _invoiceNumsRepository.GetNewNumber();
            var merchantHouseNoLine = $"{merchant.HouseNo} " + (merchant.AppartmentNo != null ? $"lok. {merchant.AppartmentNo}" : "");
            var buyerHouseNoLine = $"{buyerAddress.HouseNo} " + (buyerAddress.AppartmentNo != null ? $"lok. {buyerAddress.AppartmentNo}" : "");
            var merchantAddress = $"{merchant.Street} {merchantHouseNoLine}, {merchant.PostCode}, {merchant.City}, {merchant.Country}";
            var buyerAddressLine = $"{buyerAddress.Street} {buyerHouseNoLine}, {buyerAddress.PostCode}, {buyerAddress.City}, {buyerAddress.Country}";
            if (merchant.IsVATExempt) {
                nettAmount = amount /100;
                vatRate = "zw.";
            }
            else
            {
                nettAmount = amount / 1.23m / 100;
                vatRate = "23%";
            }
            var grossAmount = amount / 100;
            var vatAmount = grossAmount - nettAmount;
            var nettAmountTxt = nettAmount.ToString("N2");
            var grossAmountTxt = grossAmount.ToString("N2");
            var vatAmountTxt = vatAmount.ToString("N2");
            // Create a new PDF document
            PdfDocument document = new PdfDocument();
            document.Info.Title = $"Faktura VAT nr. {invoiceNumber}";

            // Add a page
            PdfPage page = document.AddPage();
            page.Size = PdfSharp.PageSize.A4;
            page.Orientation = PdfSharp.PageOrientation.Portrait;

            // Get an XGraphics object for drawing
            XGraphics gfx = XGraphics.FromPdfPage(page);

            // Create fonts
            XFont titleFont = new XFont("Default", 20, XFontStyleEx.Bold);
            XFont headerFont = new XFont("Default", 14, XFontStyleEx.Bold);
            XFont regularFontBold = new XFont("Default", 10, XFontStyleEx.Bold);
            XFont regularFont = new XFont("Default", 10);

            // Define the colors
            XBrush brush = new XSolidBrush(XColor.FromArgb(250, 250, 250)); 
            XBrush blackBrush = new XSolidBrush(XColor.FromArgb(0, 0, 0)); 

            // Draw the background
            gfx.DrawRectangle(brush, 0, 0, page.Width, page.Height);

            // Draw the title
            gfx.DrawString($"Faktura VAT nr. {invoiceNumber}", titleFont, blackBrush, new XRect(0, 50, page.Width, page.Height), XStringFormats.TopCenter);

            // Define the initial vertical position
            var issuerYPos = 120;
            var issuedYPost = 120;
            var merchantYPos = 280;
            var buyerYPos = 280;
            var lineSpacing = 20; // Space between lines
            // Define the page layout margins
            var leftMargin = 40;
            var rightMargin = (int)page.Width - 40; // Adjust as needed
            var topMargin = 120;
            var columnWidth = (int)page.Width / 3; // Middle point of the page for two-column layout

            // NOTE (i18n): the labels below are INTENTIONALLY in Polish. This is a Polish VAT invoice
            // (faktura VAT) issued by a Polish entity; its wording is governed by Polish tax law, not UI
            // localization. It is deliberately excluded from the English-default sweep — any change here is
            // a fiscal/legal decision and must be reviewed by an accountant/lawyer, not translated ad hoc.
            gfx.DrawString("Wystawione przez:", regularFontBold, blackBrush, new XRect(leftMargin, issuerYPos, columnWidth, page.Height), XStringFormats.TopLeft);
            var issuerLineY = issuerYPos;
            foreach (var line in IssuerLines(merchant))
            {
                issuerLineY += lineSpacing;
                gfx.DrawString(line, regularFont, blackBrush, new XRect(leftMargin, issuerLineY, columnWidth - leftMargin, lineSpacing), XStringFormats.TopLeft);
            }


            gfx.DrawString("Data wystawienia:", regularFontBold, blackBrush, new XRect(leftMargin + columnWidth, issuedYPost, columnWidth, page.Height), XStringFormats.TopLeft);
            gfx.DrawString($"dn. {DateTime.UtcNow.ToString("dd.MM.yyyy")} roku", regularFont, blackBrush, new XRect(leftMargin + columnWidth, issuedYPost + lineSpacing, columnWidth, page.Height), XStringFormats.TopLeft);


            gfx.DrawString("Data sprzedaży:", regularFontBold, blackBrush, new XRect(leftMargin + columnWidth * 2, issuedYPost, columnWidth, page.Height), XStringFormats.TopLeft);
            gfx.DrawString($"dn. {DateTime.UtcNow.ToString("dd.MM.yyyy")} roku", regularFont, blackBrush, new XRect(leftMargin + columnWidth * 2, issuedYPost + lineSpacing, columnWidth, page.Height), XStringFormats.TopLeft);

            // Draw the header for the seller
            gfx.DrawString("Sprzedawca:", headerFont, blackBrush, new XRect(leftMargin, merchantYPos, columnWidth - leftMargin, lineSpacing), XStringFormats.TopLeft);
            merchantYPos += lineSpacing;
            gfx.DrawString(merchant.CompanyName, regularFont, blackBrush, new XRect(leftMargin, merchantYPos, columnWidth - leftMargin, lineSpacing), XStringFormats.TopLeft);
            merchantYPos += lineSpacing;
            gfx.DrawString($"{merchant.Street} {merchantHouseNoLine}", regularFont, blackBrush, new XRect(leftMargin, merchantYPos, columnWidth - leftMargin, lineSpacing), XStringFormats.TopLeft);
            merchantYPos += lineSpacing;
            gfx.DrawString($"{merchant.PostCode} {merchant.City}", regularFont, blackBrush, new XRect(leftMargin, merchantYPos, columnWidth - leftMargin, lineSpacing), XStringFormats.TopLeft);
            merchantYPos += lineSpacing;
            gfx.DrawString(merchant.Country, regularFont, blackBrush, new XRect(leftMargin, merchantYPos, columnWidth - leftMargin, lineSpacing), XStringFormats.TopLeft);
            merchantYPos += lineSpacing;
            gfx.DrawString($"NIP {merchant.CompanyTaxId}", regularFont, blackBrush, new XRect(leftMargin, merchantYPos, columnWidth - leftMargin, lineSpacing), XStringFormats.TopLeft);

            // Draw the header for the buyer
            gfx.DrawString("Kupujący:", headerFont, blackBrush, new XRect(columnWidth*2, buyerYPos, rightMargin - columnWidth, lineSpacing), XStringFormats.TopLeft);
            buyerYPos += lineSpacing;
            gfx.DrawString(buyerAddress.FirstName + " " + buyerAddress.LastName, regularFont, blackBrush, new XRect(columnWidth * 2, buyerYPos, rightMargin - columnWidth, lineSpacing), XStringFormats.TopLeft);
            buyerYPos += lineSpacing;
            gfx.DrawString(buyerAddress.Street + " " + buyerHouseNoLine, regularFont, blackBrush, new XRect(columnWidth * 2, buyerYPos, rightMargin - columnWidth, lineSpacing), XStringFormats.TopLeft);
            buyerYPos += lineSpacing;
            gfx.DrawString(buyerAddress.PostCode + " " + buyerAddress.City, regularFont, blackBrush, new XRect(columnWidth * 2, buyerYPos, rightMargin - columnWidth, lineSpacing), XStringFormats.TopLeft);
            buyerYPos += lineSpacing;
            gfx.DrawString(buyerAddress.Country, regularFont, blackBrush, new XRect(columnWidth * 2, buyerYPos, rightMargin - columnWidth, lineSpacing), XStringFormats.TopLeft);

            int tableStartY = 480;
            int columnSpacing = 70; // Adjust the spacing between the columns as needed

            // Draw the table headers with adjusted positions
            gfx.DrawString("Ilość", regularFontBold, blackBrush, new XRect(40, tableStartY, columnSpacing, page.Height), XStringFormats.TopLeft);
            gfx.DrawString("Usługa", regularFontBold, blackBrush, new XRect(100, tableStartY, columnSpacing, page.Height), XStringFormats.TopLeft);
            gfx.DrawString("Netto", regularFontBold, blackBrush, new XRect(175, tableStartY, columnSpacing, page.Height), XStringFormats.TopLeft);
            gfx.DrawString("Stawka VAT", regularFontBold, blackBrush, new XRect(250, tableStartY, columnSpacing, page.Height), XStringFormats.TopLeft);
            gfx.DrawString("Wartość VAT", regularFontBold, blackBrush, new XRect(325, tableStartY, columnSpacing, page.Height), XStringFormats.TopLeft);
            gfx.DrawString("Brutto", regularFontBold, blackBrush, new XRect(450, tableStartY, columnSpacing, page.Height), XStringFormats.TopLeft);

            // Draw the table content
            gfx.DrawString("1.", regularFont, blackBrush, new XRect(40, tableStartY + 20, 50, page.Height), XStringFormats.TopLeft);
            gfx.DrawString("Subskrypcja", regularFont, blackBrush, new XRect(100, tableStartY + 20, 50, page.Height), XStringFormats.TopLeft);
            gfx.DrawString($"{nettAmountTxt} {currency}", regularFont, blackBrush, new XRect(175, tableStartY + 20, 50, page.Height), XStringFormats.TopLeft);
            gfx.DrawString(vatRate, regularFont, blackBrush, new XRect(250, tableStartY + 20, 50, page.Height), XStringFormats.TopLeft);
            gfx.DrawString($"{vatAmountTxt} {currency}", regularFont, blackBrush, new XRect(325, tableStartY + 20, 50, page.Height), XStringFormats.TopLeft);
            gfx.DrawString($"{grossAmountTxt} {currency}", regularFont, blackBrush, new XRect(450, tableStartY + 20, page.Width, page.Height), XStringFormats.TopLeft);

            // Draw the total
            gfx.DrawString($"Kwota należna ogółem: {grossAmount.ToString("N2")} {currency}", regularFont, blackBrush, new XRect(40, tableStartY + 80, page.Width, page.Height), XStringFormats.TopLeft);

            // Save the document into a MemoryStream
            MemoryStream stream = new MemoryStream();
            document.Save(stream, false);
            _logger.LogInformation($"Generated an invoice number: {invoiceNumber}");

            // The invoice PDF is returned as an email Attachement (how the buyer receives it). Archival
            // upload was Azure Blob (now removed — it was inert/threw). TODO: Polish VAT invoicing will
            // need PDF archival; when it lands it goes to Cloudflare R2 (the invoice address is already
            // collected on the Subscribe form for exactly that). Not built now — just no dead Azure call.
            var result = new Attachement(invoiceNumber, stream.ToArray());
            return result;
        }
    }
}