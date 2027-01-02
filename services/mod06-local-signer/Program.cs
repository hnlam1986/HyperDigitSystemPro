using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using iText.Bouncycastle.X509;
using iText.Commons.Bouncycastle.Cert;
using iText.IO.Font;
using iText.IO.Font.Constants;
using iText.Kernel.Colors;
using iText.Kernel.Font;
using iText.Kernel.Geom;
using iText.Kernel.Pdf;
using iText.Signatures;
using Org.BouncyCastle.Security;

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.UseUrls("http://127.0.0.1:5060");
builder.Services.AddCors(opt =>
    opt.AddDefaultPolicy(p => p.SetIsOriginAllowed(_ => true).AllowAnyHeader().AllowAnyMethod()));

var app = builder.Build();
app.UseCors();

app.MapGet("/health", () => Results.Ok(new
{
    status = "ok",
    service = "mod06-local-usb-token-signer",
    machine = Environment.MachineName
}));

/// <summary>
/// Lists all active personal digital certificates with private keys in Windows Certificate Store (CurrentUser\My),
/// which automatically includes all plugged-in Vietnamese USB Tokens (Ban Cơ yếu, VNPT-CA, Viettel-CA, BKAV-CA, FPT-CA).
/// </summary>
app.MapGet("/certificates", () =>
{
    using var store = new X509Store(StoreName.My, StoreLocation.CurrentUser);
    store.Open(OpenFlags.ReadOnly);
    var now = DateTime.Now;
    var certs = store.Certificates
        .Cast<X509Certificate2>()
        .Where(c => c.HasPrivateKey && c.NotBefore <= now && c.NotAfter >= now)
        .Select(c => new
        {
            thumbprint = c.Thumbprint,
            subject = c.Subject,
            issuer = c.Issuer,
            friendly_name = string.IsNullOrWhiteSpace(c.FriendlyName) ? c.GetNameInfo(X509NameType.SimpleName, false) : c.FriendlyName,
            valid_from = c.NotBefore,
            valid_to = c.NotAfter
        })
        .ToList();
    return Results.Ok(certs);
});

app.MapPost("/sign-pdf", (LocalSignPdfRequest req) =>
{
    if (string.IsNullOrWhiteSpace(req.Thumbprint) || string.IsNullOrWhiteSpace(req.PdfBase64))
    {
        return Results.BadRequest(new { error = "Thiếu thumbprint chứng thư số hoặc PdfBase64." });
    }

    using var store = new X509Store(StoreName.My, StoreLocation.CurrentUser);
    store.Open(OpenFlags.ReadOnly);
    var cert = store.Certificates
        .Find(X509FindType.FindByThumbprint, req.Thumbprint.Replace(" ", ""), validOnly: false)
        .Cast<X509Certificate2>()
        .FirstOrDefault(c => c.HasPrivateKey);

    if (cert is null)
    {
        return Results.NotFound(new { error = $"Không tìm thấy USB Token / chứng thư số thumbprint '{req.Thumbprint}'." });
    }

    byte[] rawPdf = Convert.FromBase64String(req.PdfBase64);
    var vnNow = DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(7));
    var isoTs = vnNow.ToString("yyyy-MM-ddTHH:mm:ss+07:00");
    var signerOrg = string.IsNullOrWhiteSpace(req.SignerOrg)
        ? cert.GetNameInfo(X509NameType.SimpleName, false)
        : req.SignerOrg.Trim();

    var bcCert = DotNetUtilities.FromX509Certificate(cert);
    var chain = new IX509Certificate[] { new X509CertificateBC(bcCert) };
    IExternalSignature extSig = new WindowsTokenRsaExternalSignature(cert);

    using var inMs = new MemoryStream(rawPdf);
    using var outMs = new MemoryStream();
    var reader = new PdfReader(inMs);
    var signer = new PdfSigner(reader, outMs, new StampingProperties().UseAppendMode());

    var pageSize = signer.GetDocument().GetFirstPage().GetPageSize();
    var rect = new Rectangle(
        Math.Max(10f, pageSize.GetWidth() - 215f - 18f),
        Math.Max(10f, pageSize.GetHeight() - 56f - 14f),
        215f,
        56f);

    signer.SetFieldName("HyperDigit_TT05_Sig1");
    signer.GetSignatureAppearance()
        .SetPageNumber(1)
        .SetPageRect(rect)
        .SetReason("Chứng thực lưu trữ điện tử theo Thông tư 05/2025/TT-BNV")
        .SetLocation("Việt Nam")
        .SetLayer2Font(LoadWinFont())
        .SetLayer2FontSize(10f)
        .SetLayer2FontColor(ColorConstants.BLACK)
        .SetRenderingMode(PdfSignatureAppearance.RenderingMode.DESCRIPTION)
        .SetLayer2Text($"Ký bởi: {signerOrg}\nThời gian ký: {isoTs}\nChứng thực lưu trữ TT05");

    signer.SignDetached(extSig, chain, null, null, null, 0, PdfSigner.CryptoStandard.CADES);

    return Results.Ok(new
    {
        signed_pdf_base64 = Convert.ToBase64String(outMs.ToArray()),
        certificate_subject = cert.Subject,
        signer_org = signerOrg,
        signed_at = isoTs
    });
});

app.Run();

static PdfFont LoadWinFont()
{
    const string winTimes = @"C:\Windows\Fonts\times.ttf";
    if (File.Exists(winTimes))
    {
        try
        {
            return PdfFontFactory.CreateFont(winTimes, PdfEncodings.IDENTITY_H, PdfFontFactory.EmbeddingStrategy.PREFER_EMBEDDED);
        }
        catch { }
    }
    return PdfFontFactory.CreateFont(StandardFonts.TIMES_ROMAN);
}

sealed record LocalSignPdfRequest(string Thumbprint, string PdfBase64, string? SignerOrg);

/// <summary>
/// Delegates RSA-SHA256 signing directly to Windows CNG/CSP USB Token private key
/// (triggers the vendor's official PIN dialog without ever exporting the private key).
/// </summary>
sealed class WindowsTokenRsaExternalSignature(X509Certificate2 cert) : IExternalSignature
{
    public string GetDigestAlgorithmName() => DigestAlgorithms.SHA256;
    public string GetSignatureAlgorithmName() => "RSA";
    public ISignatureMechanismParams? GetSignatureMechanismParameters() => null;

    public byte[] Sign(byte[] message)
    {
        using var rsa = cert.GetRSAPrivateKey()
            ?? throw new InvalidOperationException("USB Token không hỗ trợ ký RSA.");
        return rsa.SignData(message, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
    }
}

