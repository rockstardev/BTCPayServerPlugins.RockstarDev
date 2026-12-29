using System.IO.Compression;
using BTCPayServer.Abstractions.Contracts;
using BTCPayServer.Abstractions.Models;
using BTCPayServer.Configuration;
using BTCPayServer.RockstarDev.Plugins.VendorPay.Data.Models;
using BTCPayServer.RockstarDev.Plugins.VendorPay.Services.Helpers;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Xunit;

namespace BTCPayServer.Plugins.Tests;

public class InvoicesDownloadHelperTests : IDisposable
{
    private readonly DirectoryInfo _storage = Directory.CreateTempSubdirectory();

    public void Dispose() => _storage.Delete(recursive: true);

    [Fact]
    public async Task LocalInvoiceUsesTheStoredFilenameForDiskAndZip()
    {
        const string name = "invoice 日本 + 10%20.pdf";
        var storedName = $"{Guid.NewGuid()}-{name}";
        await File.WriteAllTextAsync(Path.Combine(_storage.FullName, storedName), "invoice contents", TestContext.Current.CancellationToken);

        var result = await Download(Uri.EscapeDataString(storedName));

        using var zip = new ZipArchive(new MemoryStream(Assert.IsType<FileContentResult>(result).FileContents));
        var entry = Assert.Single(zip.Entries);
        Assert.Equal($"Vendor - 1970-01-{name}", entry.FullName);
        using var reader = new StreamReader(entry.Open());
        Assert.Equal("invoice contents", await reader.ReadToEndAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task DecodedFilenameCannotContainAPathSeparator()
    {
        await Assert.ThrowsAsync<InvalidDataException>(() => Download("folder%2Finvoice.pdf"));
    }

    private async Task<IActionResult> Download(string escapedName)
    {
        var directories = Options.Create(new DataDirectories { StorageDir = _storage.FullName });
        using var client = new HttpClient();
        var helper = new InvoicesDownloadHelper(new LocalFiles(escapedName), directories, client);
        var invoice = new PayrollInvoice
        {
            InvoiceFilename = "file-id",
            CreatedAt = DateTimeOffset.UnixEpoch,
            User = new PayrollUser { Name = "Vendor" }
        };

        return await helper.Process([invoice], new Uri("https://example.com/"));
    }

    private sealed class LocalFiles(string escapedName) : IFileService
    {
        public Task<string?> GetFileUrl(Uri baseUri, string fileId) =>
            Task.FromResult<string?>(new Uri(baseUri, $"LocalStorage/{escapedName}").AbsoluteUri);

        public Task<bool> IsAvailable() => throw new NotSupportedException();
        public Task<IStoredFile> AddFile(IFormFile file, string userId) => throw new NotSupportedException();
        public Task RemoveFile(string fileId, string userId) => throw new NotSupportedException();
        public Task<UploadImageResultModel> UploadImage(IFormFile file, string userId, long maxFileSizeInBytes) =>
            throw new NotSupportedException();
    }
}
