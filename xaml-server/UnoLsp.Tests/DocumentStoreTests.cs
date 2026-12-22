using OmniSharp.Extensions.LanguageServer.Protocol;
using UnoLsp.Server;

namespace UnoLsp.Tests;

public class DocumentStoreTests
{
    private static readonly DocumentUri Uri = DocumentUri.From("file:///a/MainPage.xaml");

    [Fact]
    public void Open_then_Get_returns_text()
    {
        var store = new DocumentStore();
        store.Open(Uri, "<Page/>", 1);
        Assert.Equal("<Page/>", store.Get(Uri)!.Text);
    }

    [Fact]
    public void Update_replaces_text_and_version()
    {
        var store = new DocumentStore();
        store.Open(Uri, "<Page/>", 1);
        store.Update(Uri, "<Grid/>", 2);
        var doc = store.Get(Uri)!;
        Assert.Equal("<Grid/>", doc.Text);
        Assert.Equal(2, doc.Version);
    }

    [Fact]
    public void Close_removes_document()
    {
        var store = new DocumentStore();
        store.Open(Uri, "<Page/>", 1);
        store.Close(Uri);
        Assert.Null(store.Get(Uri));
    }
}
