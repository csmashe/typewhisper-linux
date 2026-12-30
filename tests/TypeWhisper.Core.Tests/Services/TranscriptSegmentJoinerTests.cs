using TypeWhisper.Core.Services;

namespace TypeWhisper.Core.Tests.Services;

public sealed class TranscriptSegmentJoinerTests
{
    [Theory]
    [InlineData("explained the tide to", "The visitors", "explained the tide to The visitors")]
    [InlineData("the value", "(ten)", "the value (ten)")]
    [InlineData("50%", "of them", "50% of them")]
    [InlineData("first line\nsecond line", "third\nfourth", "first line\nsecond line third\nfourth")]
    // Chinese and Japanese.
    [InlineData("你好，", "世界！", "你好，世界！")]
    [InlineData("今日は", "いい天気です。", "今日はいい天気です。")]
    [InlineData("データ", "ベース", "データベース")]
    [InlineData("他说“你好”", "然后走了", "他说“你好”然后走了")]
    [InlineData("他写了“同意", "”3次", "他写了“同意”3次")]
    [InlineData("等等……", "“好”", "等等……“好”")]
    [InlineData("𠮷野家", "𠮷田", "𠮷野家𠮷田")]
    [InlineData("葛\U000E0100", "城", "葛\U000E0100城")]
    [InlineData("すごい～", "本当", "すごい～本当")]
    [InlineData("ＡＢＣ", "１２３", "ＡＢＣ １２３")]
    // Korean, Thai and mixed text.
    [InlineData("안녕하세요", "여러분", "안녕하세요 여러분")]
    [InlineData("สวัสดี", "ครับ", "สวัสดี ครับ")]
    [InlineData("我用", "iPhone", "我用 iPhone")]
    [InlineData("iPhone", "很好", "iPhone 很好")]
    [InlineData("he said “hi”", "“bye”", "he said “hi” “bye”")]
    // Punctuation at the start of a segment.
    [InlineData("hello", ", world", "hello, world")]
    [InlineData("hello", ".", "hello.")]
    [InlineData("hello", "...", "hello...")]
    [InlineData("really", "?!", "really?!")]
    [InlineData("wait", "; then: go", "wait; then: go")]
    [InlineData("hello", "。", "hello。")]
    [InlineData("مرحبا", "، أهلا", "مرحبا، أهلا")]
    [InlineData("he said “hello", "” and left", "he said “hello” and left")]
    [InlineData("Han sa", "”hej”", "Han sa ”hej”")]
    [InlineData("(see below", ") and more", "(see below) and more")]
    [InlineData("and", "’tis true", "and ’tis true")]
    [InlineData("we use", ".NET", "we use .NET")]
    [InlineData("about", ".5", "about .5")]
    [InlineData("so", "...and then", "so ...and then")]
    [InlineData(".", "Hello", ". Hello")]
    // Nothing to join.
    [InlineData("", "hello", "hello")]
    [InlineData("hello", "", "hello")]
    public void Append_SeparatesSegmentsAsTheirScriptDoes(string text, string segment, string expected) =>
        Assert.Equal(expected, TranscriptSegmentJoiner.Append(text, segment));
}
