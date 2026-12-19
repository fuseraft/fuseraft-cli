using System.Text;
using MimeKit;
using OpenMcdf;
using fuseraft.Infrastructure.Util;

namespace FuseraftCli.Tests;

public sealed class EmailReaderTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("fuseraft-email-");

    public void Dispose() => _dir.Delete(recursive: true);

    /// <summary>A forwarded email with a text and HTML body, a photo, a PDF and an email attached.</summary>
    internal static byte[] Eml(byte[]? photo = null, byte[]? pdf = null)
    {
        var inner = new MimeMessage();
        inner.From.Add(new MailboxAddress("Sam", "sam@example.com"));
        inner.Subject = "Original thread";
        inner.Body = new TextPart("plain") { Text = "The first message." };

        var body = new BodyBuilder { TextBody = "Hi,\n\n\n\nThe receipt is attached.\n\nDana", HtmlBody = "<p>Hi, the <b>receipt</b>.</p>" };
        body.Attachments.Add("IMG_2041.jpg", photo ?? PdfPageImagesTests.TinyJpeg, ContentType.Parse("image/jpeg"));
        body.Attachments.Add("invoice.pdf", pdf ?? PdfPageImagesTests.Pdf("Invoice 7 total $120.00"), ContentType.Parse("application/pdf"));
        body.Attachments.Add(new MessagePart { Message = inner });
        var message = new MimeMessage();
        message.From.Add(new MailboxAddress("Dana Ortiz", "dana@example.com"));
        message.To.Add(new MailboxAddress("", "me@example.com"));
        message.Cc.Add(new MailboxAddress("", "ap@example.com"));
        message.Subject = "Fwd: receipt";
        message.Date = new DateTimeOffset(2026, 11, 3, 9, 30, 0, TimeSpan.Zero);
        message.Body = body.ToMessageBody();
        using var stream = new MemoryStream();
        message.WriteTo(stream);
        return stream.ToArray();
    }

    private string Save(string name, byte[] bytes)
    {
        var path = Path.Combine(_dir.FullName, name);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    [Fact]
    public void Eml_GivesHeadersBodyAndEachAttachmentsText()
    {
        var (text, info) = EmailReader.Extract(Save("fwd.eml", Eml()));

        Assert.Equal("Email — 3 attachment(s)", info);
        Assert.Contains("From: \"Dana Ortiz\" <dana@example.com>\nTo: me@example.com\nCc: ap@example.com", text);
        Assert.Contains("Subject: Fwd: receipt\nAttachments: IMG_2041.jpg, invoice.pdf, Original thread.eml", text);
        Assert.Contains("Hi,\n\nThe receipt is attached.", text);
        Assert.Contains("--- Attachment: IMG_2041.jpg", text);
        Assert.Contains("[A picture: inspect_file on the email shows it.]", text);
        Assert.Contains("[PDF — 1 page(s)]\nInvoice 7 total $120.00", text);
        Assert.Contains("--- Attachment: Original thread.eml — an email ---\nFrom: \"Sam\" <sam@example.com>", text);
        Assert.Contains("The first message.", text);
    }

    [Fact]
    public void Eml_WithOnlyHtml_GivesTheHtmlsText()
    {
        var message = new MimeMessage { Subject = "News", Body = new TextPart("html") { Text = "<h1>Update</h1><p>All <b>good</b>.</p>" } };
        using var stream = new MemoryStream();
        message.WriteTo(stream);

        var (text, _) = EmailReader.Extract(Save("news.eml", stream.ToArray()));

        Assert.Contains("Update", text);
        Assert.Contains("All good.", text);
        Assert.DoesNotContain("<b>", text);
    }

    [Fact]
    public void AScannedPdfAttachment_PointsAtTheEmail_NotAPathItDoesNotHave()
    {
        var (text, _) = EmailReader.Extract(Save("scan.eml", Eml(pdf: PdfPageImagesTests.Pdf("jpeg"))));

        Assert.Contains("[Scanned pages: inspect_file on the email shows them as pictures.]", text);
        Assert.DoesNotContain("give it pages", text);
    }

    // Outlook .msg: MAPI properties in a compound file, as MS-OXMSG lays them out.

    private static void Put(Storage storage, string name, byte[] data)
    {
        using var stream = storage.CreateStream(name);
        stream.Write(data);
    }

    private static void Put(Storage storage, int id, string value) => Put(storage, $"__substg1.0_{id:X4}001F", Encoding.Unicode.GetBytes(value));

    private static byte[] Properties(int header, params (uint Tag, long Value)[] props)
    {
        var bytes = new List<byte>(new byte[header]);
        foreach (var (tag, value) in props)
            bytes.AddRange([.. BitConverter.GetBytes(tag), .. BitConverter.GetBytes(6u), .. BitConverter.GetBytes(value)]);
        return [.. bytes];
    }

    internal static string Msg(string path, Action<Storage>? body = null)
    {
        using (var root = RootStorage.Create(path))
        {
            Put(root, 0x0037, "Invoice 7");
            Put(root, 0x0C1A, "Dana Ortiz");
            Put(root, 0x5D01, "dana@example.com");
            Put(root, 0x0E04, "Me");
            Put(root, "__properties_version1.0", Properties(32, (0x00390040u, new DateTime(2026, 11, 3, 9, 30, 0, DateTimeKind.Utc).ToFileTimeUtc())));
            if (body is null) Put(root, 0x1000, "Please pay by Friday.\r\n");
            else body(root);

            var attach = root.CreateStorage("__attach_version1.0_#00000000");
            Put(attach, 0x3707, "invoice.pdf");
            Put(attach, "__substg1.0_37010102", PdfPageImagesTests.Pdf("Total due $120.00"));
            Put(attach, "__properties_version1.0", Properties(8));

            var forwarded = root.CreateStorage("__attach_version1.0_#00000001");
            Put(forwarded, 0x3001, "Earlier message");
            var nested = forwarded.CreateStorage("__substg1.0_3701000D");
            Put(nested, 0x0037, "Earlier message");
            Put(nested, 0x1000, "Sent last week.");
            Put(nested, "__properties_version1.0", Properties(24));
        }
        return path;
    }

    [Fact]
    public void Msg_GivesHeadersBodyAttachmentsAndAnAttachedEmail()
    {
        var (text, info) = EmailReader.Extract(Msg(Path.Combine(_dir.FullName, "invoice.msg")));

        Assert.Equal("Outlook email — 2 attachment(s)", info);
        Assert.Contains("From: Dana Ortiz <dana@example.com>\nTo: Me\nDate: ", text);
        Assert.Contains("Subject: Invoice 7", text);
        Assert.Contains("Please pay by Friday.", text);
        Assert.Contains("--- Attachment: invoice.pdf", text);
        Assert.Contains("Total due $120.00", text);
        Assert.Contains("--- Attachment: Earlier message.msg — an email ---\nSubject: Earlier message\n\nSent last week.", text);
        Assert.Equal(new DateTimeOffset(2026, 11, 3, 9, 30, 0, TimeSpan.Zero), EmailReader.Read(Path.Combine(_dir.FullName, "invoice.msg")).Date);
    }

    [Fact]
    public void Msg_WithOnlyACompressedRtfBody_GivesItsText()
    {
        // MS-OXRTFCP's first example, "{\rtf1\ansi\ansicpg1252\pard hello world}".
        var rtf = Convert.FromHexString("2d0000002b0000004c5a4675f1c5c7a703000a007263706731323542320af32068656c090020627705b06c647d0a800fa0");
        var path = Msg(Path.Combine(_dir.FullName, "rtf.msg"), root => Put(root, "__substg1.0_10090102", rtf));

        Assert.Contains("hello world", EmailReader.Extract(path).Text);
    }

    [Fact]
    public void Read_GoesByTheContents_NotTheExtension()
    {
        var path = Msg(Path.Combine(_dir.FullName, "misnamed.eml"));

        Assert.Equal("Invoice 7", EmailReader.Read(path).Subject);
    }
}
