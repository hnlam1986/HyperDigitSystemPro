using iText.Kernel.Pdf;
using iText.Layout;
using iText.Layout.Element;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Mod04.IndexingApi.Configuration;
using Mod04.IndexingApi.Services;
using Xunit;

namespace Mod04.IndexingApi.Tests;

public sealed class PadesSignatureServiceTests
{
    private static byte[] CreateSamplePdfBytes()
    {
        using var ms = new MemoryStream();
        using var writer = new PdfWriter(ms);
        using var pdf = new PdfDocument(writer);
        using var doc = new Document(pdf);
        doc.Add(new Paragraph("HYPERBPO TT05 Sample Archival Document"));
        doc.Close();
        return ms.ToArray();
    }

    [Fact]
    public void SignPdfWithServerCertificate_ProducesVerifiablePadesPdf()
    {
        var opts = Options.Create(new IndexingApiOptions
        {
            AllowStagingSelfSignedCert = true,
            DefaultSignerOrg = "CÔNG TY TNHH HYPERBPO"
        });
        var svc = new PadesSignatureService(opts, NullLogger<PadesSignatureService>.Instance);

        var status = svc.GetServerCertificateStatus();
        Assert.True(status.Ready);
        Assert.True(status.IsStagingTestCert);

        var rawPdf = CreateSamplePdfBytes();
        var signed = svc.SignPdfWithServerCertificate(rawPdf, "CÔNG TY TNHH HYPERBPO");

        Assert.True(signed.Verified);
        Assert.Equal(64, signed.SignedSha256.Length);
        Assert.True(signed.SignedPdfBytes.Length > rawPdf.Length);
        Assert.True(PadesSignatureService.VerifyPdfSignature(signed.SignedPdfBytes));
        Assert.False(PadesSignatureService.VerifyPdfSignature(rawPdf));
    }
}

