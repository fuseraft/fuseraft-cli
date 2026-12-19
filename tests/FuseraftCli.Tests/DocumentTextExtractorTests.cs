using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Presentation;
using fuseraft.Infrastructure.Util;
using D = DocumentFormat.OpenXml.Drawing;

namespace FuseraftCli.Tests;

public sealed class DocumentTextExtractorTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("fuseraft-doctext-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Fact]
    public void Pptx_SlidesComeInDeckOrder()
    {
        var path = Path.Combine(_dir, "deck.pptx");
        using (var document = PresentationDocument.Create(path, DocumentFormat.OpenXml.PresentationDocumentType.Presentation))
        {
            var part = document.AddPresentationPart();
            part.Presentation = new Presentation();
            // Added first but shown second: the order is the slide list's, not the parts'.
            var second = AddSlide(part, [["Rollout"]]);
            var first = AddSlide(part, [["Overview"]]);
            part.Presentation.SlideIdList = new SlideIdList(
                new SlideId { Id = 256U, RelationshipId = part.GetIdOfPart(first) },
                new SlideId { Id = 257U, RelationshipId = part.GetIdOfPart(second) });
        }

        var (text, info) = DocumentTextExtractor.Extract(path);

        Assert.Equal("=== Slide 1 ===\nOverview\n\n=== Slide 2 ===\nRollout", text.ReplaceLineEndings("\n"));
        Assert.Equal("PPTX — 2 slide(s)", info);
    }

    [Fact]
    public void Pptx_AParagraphStaysOnOneLineWhateverItsRuns()
    {
        var path = Path.Combine(_dir, "runs.pptx");
        using (var document = PresentationDocument.Create(path, DocumentFormat.OpenXml.PresentationDocumentType.Presentation))
        {
            var part = document.AddPresentationPart();
            part.Presentation = new Presentation();
            // A bold word is a run of its own; a soft line break inside a paragraph is an a:br.
            var slide = AddSlide(part, [["Handles ", "invoices", " nightly"], ["Owned by Team A"]]);
            slide.Slide!.Descendants<D.Paragraph>().Last().InsertAt(new D.Break(), 1);
            slide.Slide.Descendants<D.Paragraph>().Last().Append(new D.Run(new D.Text("and B")));
            part.Presentation.SlideIdList = new SlideIdList(new SlideId { Id = 256U, RelationshipId = part.GetIdOfPart(slide) });
        }

        var (text, _) = DocumentTextExtractor.Extract(path);

        Assert.Equal("=== Slide 1 ===\nHandles invoices nightly\nOwned by Team A and B", text.ReplaceLineEndings("\n"));
    }

    private static SlidePart AddSlide(PresentationPart part, string[][] paragraphs)
    {
        var slidePart = part.AddNewPart<SlidePart>();
        var body = new TextBody(new D.BodyProperties());
        foreach (var runs in paragraphs)
            body.Append(new D.Paragraph(runs.Select(r => new D.Run(new D.Text(r)))));
        slidePart.Slide = new Slide(new CommonSlideData(new ShapeTree(new Shape(
            new NonVisualShapeProperties(
                new NonVisualDrawingProperties { Id = 1U, Name = "Text" },
                new NonVisualShapeDrawingProperties(),
                new ApplicationNonVisualDrawingProperties()),
            new ShapeProperties(),
            body))));
        return slidePart;
    }

    [Theory]
    [InlineData("notes.csv")]
    [InlineData("page.html")]
    [InlineData("mail.eml")]
    [InlineData("memo.rtf")]
    public void TextFormats_AreReadOnlyWhenAskedFor_SoContextSourcesKeepTheirMeaning(string name)
    {
        Assert.False(DocumentTextExtractor.IsSupported(name));
        Assert.True(DocumentTextExtractor.IsSupported(name, includeTextFormats: true));
    }

    [Theory]
    [InlineData("notes.odt")]
    [InlineData("sheet.ods")]
    [InlineData("deck.odp")]
    [InlineData("mail.msg")]
    public void BinaryFormats_AreAlwaysRead(string name) => Assert.True(DocumentTextExtractor.IsSupported(name));
}
