using Cohesive.Adapters.Sql;

namespace Cohesive.Tests.Sql;

public sealed class SqlUtf8Tests
{
    [Fact]
    public void TextSizeReturnsTheValidatedByteCountAndPreservesRawCountingSemantics()
    {
        const string value = "aé😀";
        Assert.Equal(7, SqlUtf8.GetTextByteCount(value, "field"));
        Assert.Same(value, SqlUtf8.RequireText(value, "field"));
        Assert.Equal(1, SqlUtf8.GetByteCount("\0", "field"));
        Assert.Throws<ArgumentException>("field", () => SqlUtf8.GetTextByteCount("\0", "field"));
        Assert.Throws<ArgumentException>("field", () => SqlUtf8.GetTextByteCount("\uD800", "field"));
        Assert.Throws<ArgumentNullException>("field", () => SqlUtf8.GetTextByteCount(null!, "field"));
    }
}
