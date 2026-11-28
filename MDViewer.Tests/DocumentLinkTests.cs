using MDViewer.ViewModels;

namespace MDViewer.Tests;

public class DocumentLinkTests
{
    [Fact]
    public void Decodes_percent_escapes_in_the_path()
    {
        var link = DocumentLink.Parse("docs/meu%20arquivo.md");

        Assert.Equal("docs/meu arquivo.md", link.Path);
        Assert.Equal("docs/meu%20arquivo.md", link.RawPath);
        Assert.Null(link.Anchor);
    }

    [Fact]
    public void Decodes_non_ascii_names_encoded_by_markdig()
    {
        Assert.Equal("seção.md", DocumentLink.Parse("se%C3%A7%C3%A3o.md").Path);
    }

    [Fact]
    public void Splits_the_anchor_and_leaves_it_undecoded()
    {
        var link = DocumentLink.Parse("outro%20doc.md#minha-secao");

        Assert.Equal("outro doc.md", link.Path);
        Assert.Equal("minha-secao", link.Anchor);
        Assert.Equal("a%27b", DocumentLink.Parse("x.md#a%27b").Anchor);
    }

    [Theory]
    [InlineData("#secao", "", "secao")]
    [InlineData("x.md#", "x.md", null)]
    public void Handles_anchor_only_and_empty_anchor(string href, string path, string? anchor)
    {
        var link = DocumentLink.Parse(href);

        Assert.Equal(path, link.Path);
        Assert.Equal(anchor, link.Anchor);
    }

    [Fact]
    public void Keeps_invalid_escapes_as_they_are()
    {
        Assert.Equal("100%.md", DocumentLink.Parse("100%.md").Path);
    }
}
