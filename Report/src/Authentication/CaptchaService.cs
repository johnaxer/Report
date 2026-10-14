using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Caching.Memory;

namespace Report.Web.Authentication;

public interface ICaptchaCodeGenerator
{
    string CreateCode();
}

public sealed class CryptographicCaptchaCodeGenerator : ICaptchaCodeGenerator
{
    internal const string CharacterSet = "23456789ABCDEFGHJKLMNPQRSTUVWXYZ";
    public const int MinimumCodeLength = 4;
    public const int MaximumCodeLength = 6;

    public string CreateCode()
    {
        var length = RandomNumberGenerator.GetInt32(MinimumCodeLength, MaximumCodeLength + 1);
        Span<char> result = stackalloc char[length];
        for (var i = 0; i < result.Length; i++)
        {
            result[i] = CharacterSet[RandomNumberGenerator.GetInt32(CharacterSet.Length)];
        }

        return new string(result);
    }
}

public sealed record CaptchaChallenge(string Token, byte[] PngBytes);

public sealed class CaptchaService : IDisposable
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);
    private const string CachePrefix = "captcha:";
    private readonly MemoryCache _challenges = new(new MemoryCacheOptions { SizeLimit = 4096 });
    private readonly ICaptchaCodeGenerator _codeGenerator;

    public CaptchaService(ICaptchaCodeGenerator codeGenerator)
    {
        _codeGenerator = codeGenerator;
    }

    public CaptchaChallenge CreateChallenge()
    {
        var code = _codeGenerator.CreateCode();
        if (code.Length is < CryptographicCaptchaCodeGenerator.MinimumCodeLength or > CryptographicCaptchaCodeGenerator.MaximumCodeLength
            || code.Any(character => !CryptographicCaptchaCodeGenerator.CharacterSet.Contains(character)))
        {
            throw new InvalidOperationException("The CAPTCHA generator returned an unsupported code.");
        }

        var token = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        var entry = new CaptchaEntry(Hash(token, code));
        _challenges.Set(CachePrefix + token, entry, new MemoryCacheEntryOptions
        {
            AbsoluteExpirationRelativeToNow = Lifetime,
            Size = 1
        });

        return new CaptchaChallenge(token, CaptchaPngRenderer.Render(code));
    }

    public bool ValidateAndConsume(string? token, string? answer)
    {
        if (string.IsNullOrWhiteSpace(token)
            || string.IsNullOrWhiteSpace(answer)
            || answer.Length > 32
            || !_challenges.TryGetValue(CachePrefix + token, out CaptchaEntry? entry)
            || entry is null)
        {
            return false;
        }

        _challenges.Remove(CachePrefix + token);
        if (!entry.TryConsume())
        {
            return false;
        }

        var candidate = Hash(token, answer.Trim().ToUpperInvariant());
        return CryptographicOperations.FixedTimeEquals(entry.Digest, candidate);
    }

    public void Dispose() => _challenges.Dispose();

    private static byte[] Hash(string token, string code) =>
        SHA256.HashData(Encoding.UTF8.GetBytes(token + ":" + code));

    private sealed class CaptchaEntry(byte[] digest)
    {
        private int _consumed;
        public byte[] Digest { get; } = digest;
        public bool TryConsume() => Interlocked.Exchange(ref _consumed, 1) == 0;
    }
}

internal static class CaptchaPngRenderer
{
    private const int Width = 160;
    private const int Height = 48;

    public static byte[] Render(string code)
    {
        using var bitmap = new Bitmap(Width, Height, PixelFormat.Format24bppRgb);
        using var graphics = Graphics.FromImage(bitmap);
        graphics.SmoothingMode = SmoothingMode.AntiAlias;
        graphics.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        graphics.Clear(Color.FromArgb(233, 232, 240));

        var linePalette = new[]
        {
            Color.FromArgb(150, 91, 46, 116), Color.FromArgb(150, 74, 130, 82),
            Color.FromArgb(150, 122, 78, 137), Color.FromArgb(145, 102, 112, 105),
            Color.FromArgb(150, 53, 97, 73)
        };
        for (var i = 0; i < 7; i++)
        {
            using var pen = new Pen(linePalette[RandomNumberGenerator.GetInt32(linePalette.Length)], 1f);
            graphics.DrawLine(pen,
                RandomNumberGenerator.GetInt32(Width), RandomNumberGenerator.GetInt32(Height),
                RandomNumberGenerator.GetInt32(Width), RandomNumberGenerator.GetInt32(Height));
        }

        var textPalette = new[]
        {
            Color.FromArgb(31, 31, 55), Color.FromArgb(45, 27, 68),
            Color.FromArgb(29, 45, 62), Color.FromArgb(62, 31, 73)
        };
        using var font = new Font("Times New Roman", 30, FontStyle.Bold, GraphicsUnit.Pixel);
        using var format = new StringFormat(StringFormat.GenericTypographic)
        {
            Alignment = StringAlignment.Center,
            LineAlignment = StringAlignment.Center
        };
        var slotWidth = 24f;
        var startX = (Width - code.Length * slotWidth) / 2f;
        for (var index = 0; index < code.Length; index++)
        {
            var state = graphics.Save();
            graphics.TranslateTransform(
                startX + slotWidth * (index + .5f) + RandomNumberGenerator.GetInt32(-2, 3),
                Height / 2f + RandomNumberGenerator.GetInt32(-2, 3));
            graphics.RotateTransform(RandomNumberGenerator.GetInt32(-12, 13));
            using var brush = new SolidBrush(textPalette[RandomNumberGenerator.GetInt32(textPalette.Length)]);
            graphics.DrawString(code[index].ToString(), font, brush, 0, 0, format);
            graphics.Restore(state);
        }

        for (var i = 0; i < 4; i++)
        {
            using var pen = new Pen(linePalette[RandomNumberGenerator.GetInt32(linePalette.Length)], 1f);
            graphics.DrawLine(pen, 0, RandomNumberGenerator.GetInt32(Height),
                Width - 1, RandomNumberGenerator.GetInt32(Height));
        }
        for (var i = 0; i < 60; i++)
        {
            using var brush = new SolidBrush(Color.FromArgb(
                RandomNumberGenerator.GetInt32(75, 155),
                RandomNumberGenerator.GetInt32(75, 155),
                RandomNumberGenerator.GetInt32(85, 165)));
            graphics.FillRectangle(brush, RandomNumberGenerator.GetInt32(Width),
                RandomNumberGenerator.GetInt32(Height), 1, 1);
        }

        using var output = new MemoryStream();
        bitmap.Save(output, ImageFormat.Png);
        return output.ToArray();
    }

}
