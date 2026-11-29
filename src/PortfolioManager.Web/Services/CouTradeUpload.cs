// COU addition (see cou/README.md): Import > Share trades also takes an Excel workbook (.xlsx), such as Moomoo's
// financial year summary. The trades sheet is turned into CSV text here, so the preview, the base64 round trip to the
// import, and the parsers all stay as they are.
using System.Xml;
using PortfolioManager.Core.Imports;

namespace PortfolioManager.Web.Services;

public static class CouTradeUpload
{
    public static async Task<(string? Text, string? Error)> ReadAsync(IFormFile? file)
    {
        if (file is null || !XlsxCsv.IsWorkbook(file.FileName))
            return await CsvUpload.ReadAsync(file);
        if (file.Length <= 0)
            return (null, "Choose a CSV or Excel file to upload.");
        if (file.Length > CsvImport.MaxFileBytes)
            return (null, $"The file is too large. The limit is {CsvImport.MaxFileBytes / (1024 * 1024)} MB; split it into smaller files.");

        using var buffer = new MemoryStream();
        await file.CopyToAsync(buffer);
        buffer.Position = 0;
        try
        {
            var text = BrokerCsv.WorkbookTrades(XlsxCsv.Read(buffer));
            return text.Trim().Length == 0 ? (null, "The workbook has no sheet with anything in it.") : (text, null);
        }
        catch (Exception e) when (e is InvalidDataException or XmlException)
        {
            return (null, "The file couldn't be read as an Excel workbook (.xlsx). Save it from Excel as .xlsx or .csv and try again.");
        }
    }
}
