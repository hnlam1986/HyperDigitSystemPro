using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using iText.Bouncycastle.Crypto;
using iText.Bouncycastle.X509;
using iText.Commons.Bouncycastle.Cert;
using iText.IO.Font;
using iText.IO.Font.Constants;
using iText.Kernel.Colors;
using iText.Kernel.Font;
using iText.Kernel.Geom;
using iText.Kernel.Pdf;
using iText.Signatures;
using Microsoft.Extensions.Options;
using Mod04.IndexingApi.Configuration;
using Org.BouncyCastle.Security;

namespace Mod04.IndexingApi.Services;

public sealed record CertificateStatusDto(
    bool Ready,
    string Mode,
    string Subject,
    string Issuer,
    string Thumbprint,
    DateTimeOffset ValidFrom,
    DateTimeOffset ValidTo,
    bool IsStagingTestCert);

public sealed record SignedPdfOutcome(
    byte[] SignedPdfBytes,
    string SignedSha256,
    bool Verified,
    string IsoTimestamp,
    string SignerOrg,
    string Mode);

/// <summary>
/// MOD-06 PAdES Digital Signature Engine (iText7 8.x):
///   - Top-right corner of Page 1, Times New Roman / Serif 10pt black, upright, ISO 8601 +07:00 (SRS 5.6).
///   - Supports centralized Server PFX/HSM or Staging Test CA, plus cryptographic verification of externally signed PDFs
///     from the Windows Local USB Token Agent (127.0.0.1:5060).
/// </summary>
public sealed class PadesSignatureService
{
    private readonly IndexingApiOptions _options;
    private readonly X509Certificate2? _serverCert;
    private readonly bool _isStagingTestCert;

    public PadesSignatureService(IOptions<IndexingApiOptions> options, ILogger<PadesSignatureService> logger)
    {
        _options = options.Value;
        if (!string.IsNullOrWhiteSpace(_options.SigningPfxPath) && File.Exists(_options.SigningPfxPath))
        {
            _serverCert = X509CertificateLoader.LoadPkcs12FromFile(
                _options.SigningPfxPath,
                _options.SigningPfxPassword,
                X509KeyStorageFlags.Exportable);
            _isStagingTestCert = false;
            logger.LogInformation("MOD-06 loaded Server PFX/HSM certificate: {Subject}", _serverCert.Subject);
        }
        else if (_options.AllowStagingSelfSignedCert)
        {
            _serverCert = CreateStagingSelfSignedCertificate(_options.DefaultSignerOrg);
            _isStagingTestCert = true;
            logger.LogWarning(
                "MOD-06 initialized ephemeral Staging Test CA certificate ({Subject}); configure SigningPfxPath or Local USB Token Agent for Production.",
                _serverCert.Subject);
        }
    }

    public CertificateStatusDto GetServerCertificateStatus()
    {
        if (_serverCert is null)
        {
            return new CertificateStatusDto(false, "SERVER_PFX_HSM", "", "", "", DateTimeOffset.MinValue, DateTimeOffset.MinValue, false);
        }
        return new CertificateStatusDto(
            Ready: DateTimeOffset.UtcNow >= _serverCert.NotBefore && DateTimeOffset.UtcNow <= _serverCert.NotAfter,
            Mode: "SERVER_PFX_HSM",
            Subject: _serverCert.Subject,
            Issuer: _serverCert.Issuer,
            Thumbprint: _serverCert.Thumbprint,
            ValidFrom: new DateTimeOffset(_serverCert.NotBefore),
            ValidTo: new DateTimeOffset(_serverCert.NotAfter),
            IsStagingTestCert: _isStagingTestCert);
    }

    public SignedPdfOutcome SignPdfWithServerCertificate(
        byte[] sourcePdfBytes,
        string? signerOrg = null,
        string? reason = null)
    {
        if (_serverCert is null)
        {
            throw new InvalidOperationException("Chưa cấu hình chứng thư số Server (SigningPfxPath) hoặc Staging Test CA.");
        }

        var effOrg = string.IsNullOrWhiteSpace(signerOrg) ? _options.DefaultSignerOrg : signerOrg.Trim();
        var vnOffset = TimeSpan.FromHours(7);
        var nowVn = DateTimeOffset.UtcNow.ToOffset(vnOffset);
        var isoTs = nowVn.ToString("yyyy-MM-ddTHH:mm:ss+07:00");

        var bcCert = DotNetUtilities.FromX509Certificate(_serverCert);
        var chain = new IX509Certificate[] { new X509CertificateBC(bcCert) };
        using var rsa = _serverCert.GetRSAPrivateKey()
            ?? throw new InvalidOperationException("Chứng thư số không chứa khóa bí mật RSA.");
        var bcKeyPair = DotNetUtilities.GetRsaKeyPair(rsa);
        IExternalSignature externalSignature = new PrivateKeySignature(
            new PrivateKeyBC(bcKeyPair.Private),
            DigestAlgorithms.SHA256);

        using var inputMs = new MemoryStream(sourcePdfBytes);
        using var outputMs = new MemoryStream();

        var reader = new PdfReader(inputMs);
        var signer = new PdfSigner(reader, outputMs, new StampingProperties().UseAppendMode());

        // SRS 5.6: Top-right corner of Page 1, Times New Roman / Serif 10pt black, upright, ISO 8601 +07:00
        var page1 = signer.GetDocument().GetFirstPage();
        var pageSize = page1.GetPageSize();
        float boxW = 215f;
        float boxH = 56f;
        float marginRight = 18f;
        float marginTop = 14f;
        var rect = new Rectangle(
            Math.Max(10f, pageSize.GetWidth() - boxW - marginRight),
            Math.Max(10f, pageSize.GetHeight() - boxH - marginTop),
            boxW,
            boxH);

        signer.SetFieldName("HyperDigit_TT05_Sig1");
        var appearance = signer.GetSignatureAppearance();
        appearance
            .SetPageNumber(1)
            .SetPageRect(rect)
            .SetReason(reason ?? "Chứng thực lưu trữ điện tử theo Thông tư 05/2025/TT-BNV")
            .SetLocation("Việt Nam")
            .SetLayer2Font(LoadSignatureFont())
            .SetLayer2FontSize(10f)
            .SetLayer2FontColor(ColorConstants.BLACK)
            .SetRenderingMode(PdfSignatureAppearance.RenderingMode.DESCRIPTION)
            .SetLayer2Text($"Ký bởi: {effOrg}\nThời gian ký: {isoTs}\nChứng thực lưu trữ TT05");

        signer.SignDetached(
            externalSignature,
            chain,
            null,
            null,
            null,
            0,
            PdfSigner.CryptoStandard.CADES);

        var signedBytes = outputMs.ToArray();
        var verified = VerifyPdfSignature(signedBytes);
        if (!verified)
        {
            throw new InvalidOperationException("Xác minh chữ ký số PAdES sau khi ký thất bại — giữ nguyên bản gốc!");
        }

        var sha256 = Convert.ToHexString(SHA256.HashData(signedBytes)).ToLowerInvariant();
        return new SignedPdfOutcome(signedBytes, sha256, verified, isoTs, effOrg, "SERVER_PFX_HSM");
    }

    public static bool VerifyPdfSignature(byte[] signedPdfBytes)
    {
        try
        {
            using var ms = new MemoryStream(signedPdfBytes);
            using var reader = new PdfReader(ms);
            using var pdfDoc = new PdfDocument(reader);
            var sigUtil = new SignatureUtil(pdfDoc);
            var names = sigUtil.GetSignatureNames();
            if (names.Count == 0) return false;

            foreach (var name in names)
            {
                var pkcs7 = sigUtil.ReadSignatureData(name);
                if (!pkcs7.VerifySignatureIntegrityAndAuthenticity())
                {
                    return false;
                }
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static PdfFont LoadSignatureFont()
    {
        string[] fontCandidates =
        [
            "/usr/share/fonts/truetype/liberation/LiberationSerif-Regular.ttf",
            "/usr/share/fonts/truetype/dejavu/DejaVuSerif.ttf",
            @"C:\Windows\Fonts\times.ttf"
        ];
        foreach (var path in fontCandidates)
        {
            if (File.Exists(path))
            {
                try
                {
                    return PdfFontFactory.CreateFont(path, PdfEncodings.IDENTITY_H, PdfFontFactory.EmbeddingStrategy.PREFER_EMBEDDED);
                }
                catch
                {
                    // Fallback to standard Times-Roman
                }
            }
        }
        return PdfFontFactory.CreateFont(StandardFonts.TIMES_ROMAN);
    }

    private static X509Certificate2 CreateStagingSelfSignedCertificate(string orgName)
    {
        using var rsa = RSA.Create(2048);
        var req = new CertificateRequest(
            $"CN={orgName} (STAGING TEST CA), O={orgName}, C=VN",
            rsa,
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);
        req.CertificateExtensions.Add(
            new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.NonRepudiation, true));
        var now = DateTimeOffset.UtcNow;
        using var ephemeral = req.CreateSelfSigned(now.AddDays(-1), now.AddYears(2));
        var pfxBytes = ephemeral.Export(X509ContentType.Pfx, "staging-ephemeral");
        return X509CertificateLoader.LoadPkcs12(pfxBytes, "staging-ephemeral", X509KeyStorageFlags.Exportable);
    }
}

