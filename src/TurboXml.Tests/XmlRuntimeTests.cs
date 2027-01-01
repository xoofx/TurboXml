// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Text;
using System.Xml;

namespace TurboXml.Tests;

/// <summary>
/// Various tests that cannot be covered by test files
/// </summary>
[TestClass]
public class XmlRuntimeTests
{
    [TestMethod]
    public void TestReadmeSample()
    {
        var xml = "<?xml version=\"1.0\"?><root enabled=\"true\">Hello World!</root>";
        var handler = new MyHandler();
        XmlParser.Parse(xml, ref handler);
        // Will print:
        //
        // BeginTag(1:23): root
        // Attribute(1:28)-(1:36): enabled="true"
        // Content(1:43): Hello World!
        // EndTag(1:57): root
    }

    [TestMethod]
    public void TestXPacketProcessingInstructionsAreIgnored()
    {
        var xml = "<?xpacket begin=\"id\" id=\"W5M0MpCehiHzreSzNTczkc9d\"?><x:xmpmeta xmlns:x=\"adobe:ns:meta/\"/><?xpacket end=\"w\"?>";

        var result = ParseEvents(xml);
        var expecting = """
                        BeginTag(x:xmpmeta)
                        Attribute(xmlns:x="adobe:ns:meta/")
                        EndTagEmpty
                        """;

        Assert.AreEqual(NormalizeNewLines(expecting), result);
    }

    [TestMethod]
    public void TestXmlStylesheetProcessingInstructionIsIgnored()
    {
        var xml = """<?xml version="1.0"?><?xml-stylesheet type="text/xsl" href="style.xsl"?><root>ok</root>""";

        var result = ParseEvents(xml);
        var expecting = """
                        XmlDeclaration(version="1.0", encoding="", standalone="")
                        BeginTag(root)
                        Content(ok)
                        EndTag(root)
                        """;

        Assert.AreEqual(NormalizeNewLines(expecting), result);
    }

    [TestMethod]
    public void TestProcessingInstructionInsideElementContentIsIgnored()
    {
        var xml = """<root><?custom keep="ignored"?><child /></root>""";

        var result = ParseEvents(xml);
        var expecting = """
                        BeginTag(root)
                        BeginTag(child)
                        EndTagEmpty
                        EndTag(root)
                        """;

        Assert.AreEqual(NormalizeNewLines(expecting), result);
    }

    [TestMethod]
    public void TestProcessingInstructionDataCanReconstructSource()
    {
        const string xml = "<?custom \tdata?\r\nhere\rend?>";
        var handler = new ProcessingInstructionHandler();

        XmlParser.Parse(xml, handler);

        Assert.HasCount(1, handler.Instructions);
        var instruction = handler.Instructions[0];
        Assert.AreEqual("custom", instruction.Target);
        // The data keeps its line ends: \r\n and \r are not normalized to \n
        Assert.AreEqual(" \tdata?\r\nhere\rend", instruction.Data);
        Assert.AreEqual(xml, $"<?{instruction.Target}{instruction.Data}?>");
        Assert.AreEqual(0, instruction.Line);
        Assert.AreEqual(1, instruction.Column);
    }

    [TestMethod]
    public void TestProcessingInstructionWithoutDataIsReported()
    {
        var handler = new ProcessingInstructionHandler();

        XmlParser.Parse("<?before?>", handler);

        Assert.HasCount(1, handler.Instructions);
        Assert.AreEqual("before", handler.Instructions[0].Target);
        Assert.AreEqual(string.Empty, handler.Instructions[0].Data);
    }

    [TestMethod]
    public void TestProcessingInstructionInsideElementIsReported()
    {
        var handler = new ProcessingInstructionHandler();

        XmlParser.Parse("""<root><?custom keep="data"?><child /></root>""", handler);

        CollectionAssert.AreEqual(new[] { "root", "child" }, handler.BeginTags);
        Assert.HasCount(1, handler.Instructions);
        Assert.AreEqual("custom", handler.Instructions[0].Target);
        Assert.AreEqual(" keep=\"data\"", handler.Instructions[0].Data);
    }

    [TestMethod]
    public void TestMalformedProcessingInstructionIsRejected()
    {
        var result = ParseEvents("<root><?custom!?></root>");
        var expecting = """
                        BeginTag(root)
                        Error(Invalid processing instruction. Expecting whitespace or ?> after the target)
                        """;

        Assert.AreEqual(NormalizeNewLines(expecting), result);
    }

    [TestMethod]
    public void TestXmlDeclarationDoesNotReportProcessingInstruction()
    {
        var handler = new ProcessingInstructionHandler();

        XmlParser.Parse("""<?xml version="1.0"?><root/>""", handler);

        Assert.AreEqual(1, handler.XmlDeclarationCount);
        Assert.IsEmpty(handler.Instructions);
    }

    [TestMethod]
    public void TestDocumentTypeDeclarationIsRejectedByDefault()
    {
        var result = ParseEvents("""<!DOCTYPE root SYSTEM "file:///does-not-exist.dtd"><root/>""");

        Assert.AreEqual("Error(Unsupported XML directive starting with !)", result);
    }

    [TestMethod]
    public void TestDocumentTypeDeclarationCanBeIgnoredFromStringsAndStreams()
    {
        var options = new XmlParserOptions { IgnoreDtd = true };
        var documentTypeDeclarations = new[]
        {
            "<!DOCTYPE root>",
            """<!DOCTYPE root SYSTEM "file:///does-not-exist.dtd">""",
            """<!DOCTYPE root PUBLIC "-//Example//DTD Root 1.0//EN" "file:///does-not-exist.dtd">""",
            """<!DOCTYPE root [<!ELEMENT root (#PCDATA)><!ENTITY ignored "]>"><!-- ] --><?dtd-pi data?>]>""",
        };
        var expected = NormalizeNewLines(
            """
            BeginTag(root)
            EndTagEmpty
            """);

        foreach (var documentTypeDeclaration in documentTypeDeclarations)
        {
            var xml = $"{documentTypeDeclaration}<root/>";
            Assert.AreEqual(expected, ParseEvents(xml, options), documentTypeDeclaration);
            Assert.AreEqual(expected, ParseStreamEvents(xml, options), documentTypeDeclaration);
        }
    }

    [TestMethod]
    public void TestProcessingInstructionInsideIgnoredDocumentTypeIsNotReported()
    {
        var handler = new ProcessingInstructionHandler();
        const string xml = "<!DOCTYPE root [<?dtd-pi ignored?>]><?document-pi reported?><root/>";

        XmlParser.Parse(xml, handler, new XmlParserOptions { IgnoreDtd = true });

        Assert.HasCount(1, handler.Instructions);
        Assert.AreEqual("document-pi", handler.Instructions[0].Target);
        Assert.AreEqual(" reported", handler.Instructions[0].Data);
    }

    [TestMethod]
    public void TestIgnoredDocumentTypeDoesNotDeclareEntities()
    {
        var result = ParseEvents(
            """<!DOCTYPE root [<!ENTITY value "expanded">]><root>&value;</root>""",
            new XmlParserOptions { IgnoreDtd = true });

        Assert.AreEqual(
            NormalizeNewLines(
                """
                BeginTag(root)
                Error(Invalid entity name. Only &lt; or &gt; or &amp; or &apos; or &quot; are supported)
                """),
            result);
    }

    [TestMethod]
    public void TestMalformedDocumentTypeDeclarationsAreRejectedWhenIgnored()
    {
        var options = new XmlParserOptions { IgnoreDtd = true };
        var documents = new[]
        {
            "<!DOCTYPEroot><root/>",
            "<!DOCTYPE root SYSTEM><root/>",
            "<!DOCTYPE root [<!ELEMENT root ANY><root/>",
            "<root/><!DOCTYPE root>",
        };

        foreach (var document in documents)
        {
            var result = ParseEvents(document, options);
            Assert.IsTrue(result.Contains("Error(", StringComparison.Ordinal), result);
        }
    }

    [TestMethod]
    public void TestXmlDeclarationMustRemainFirstAfterProcessingInstruction()
    {
        var xml = """<?xpacket begin="id"?><?xml version="1.0"?><root/>""";

        var result = ParseEvents(xml);
        var expecting = """Error(Invalid XML declaration. It must be the first node in the document)""";

        Assert.AreEqual(expecting, result);
    }

    [TestMethod]
    public void TestXmlDeclarationAndDocumentTypeAfterText()
    {
        // Text of 8 or 16 characters goes through the vectorized text loop
        foreach (var text in new[] { " ", new string(' ', 8), new string(' ', 16), "a", "abcdefgh", "abcdefghijklmnop" })
        {
            var xml = $"""{text}<?xml version="1.0"?><a/>""";
            var expecting = NormalizeNewLines(
                $"""
                 Content({text})
                 Error(Invalid XML declaration. It must be the first node in the document)
                 """);
            Assert.AreEqual(expecting, ParseEvents(xml), xml);
            Assert.AreEqual(expecting, ParseStreamEvents(xml, new XmlParserOptions()), xml);
        }

        var options = new XmlParserOptions { IgnoreDtd = true };
        foreach (var text in new[] { "a", "abcdefgh", "abcdefghijklmnop", "       a" })
        {
            var xml = $"{text}<!DOCTYPE a><a/>";
            var expecting = NormalizeNewLines(
                $"""
                 Content({text})
                 Error(Invalid document type declaration)
                 """);
            Assert.AreEqual(expecting, ParseEvents(xml, options), xml);
            Assert.AreEqual(expecting, ParseStreamEvents(xml, options), xml);
        }

        // [27] Misc ::= Comment | PI | S, so whitespace may come before the document type declaration
        foreach (var text in new[] { " ", new string(' ', 8), new string(' ', 16) })
        {
            var xml = $"{text}<!DOCTYPE a><a/>";
            var expecting = NormalizeNewLines(
                $"""
                 Content({text})
                 BeginTag(a)
                 EndTagEmpty
                 """);
            Assert.AreEqual(expecting, ParseEvents(xml, options), xml);
            Assert.AreEqual(expecting, ParseStreamEvents(xml, options), xml);
        }
    }

    [TestMethod]
    public void TestCommonCharSimd()
    {
        if (!Vector128.IsHardwareAccelerated) return;

        //                012345670123456701234567012345670123456701234567012345670123456701234567
        var validNames = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ_0123456789:--------";

        var span = MemoryMarshal.Cast<char, Vector128<ushort>>(validNames.AsSpan());
        for (int i = 0; i < span.Length; i++)
        {
            Assert.IsTrue(XmlChar.IsCommonNameChar(span[i]), "Characters should match CommonNameChar");
        }

        //                  012345670123456701234567012345670123456701234567012345670123456701234567
        var invalidNames = ">=1abcde";
        span = MemoryMarshal.Cast<char, Vector128<ushort>>(invalidNames.AsSpan());
        Assert.IsFalse(XmlChar.IsCommonNameChar(span[0]), "Character should not match CommonNameChar");
    }

    struct MyHandler : IXmlReadHandler
    {
        public void OnBeginTag(ReadOnlySpan<char> name, int line, int column)
            => Console.WriteLine($"BeginTag({line + 1}:{column + 1}): {name}");

        public void OnEndTagEmpty()
            => Console.WriteLine($"EndTagEmpty");

        public void OnEndTag(ReadOnlySpan<char> name, int line, int column)
            => Console.WriteLine($"EndTag({line + 1}:{column + 1}): {name}");

        public void OnAttribute(ReadOnlySpan<char> name, ReadOnlySpan<char> value, int nameLine, int nameColumn, int valueLine, int valueColumn)
            => Console.WriteLine($"Attribute({nameLine + 1}:{nameColumn + 1})-({valueLine + 1}:{valueColumn + 1}): {name}=\"{value}\"");

        public void OnText(ReadOnlySpan<char> text, int line, int column)
            => Console.WriteLine($"Content({line + 1}:{column + 1}): {text}");
    }

    [TestMethod]
    public void TestNameStartChar()
    {
        // [4] NameStartChar	   ::=   	":" | [A-Z] | "_" | [a-z] | [#xC0-#xD6] | [#xD8-#xF6] | [#xF8-#x2FF] | [#x370-#x37D] | [#x37F-#x1FFF] | [#x200C-#x200D] | [#x2070-#x218F] | [#x2C00-#x2FEF] | [#x3001-#xD7FF] | [#xF900-#xFDCF] | [#xFDF0-#xFFFD] | [#x10000-#xEFFFF]
        var ranges = new (int, int)[]
        {
            (':', ':'),
            ('A', 'Z'),
            ('_', '_'),
            ('a', 'z'),
            (0xc0, 0xd6),
            (0xD8, 0xF6),
            (0xF8, 0x2FF),
            (0x370, 0x37D),
            (0x37F, 0x1FFF),
            (0x200C, 0x200D),
            (0x2070, 0x218F),
            (0x2C00, 0x2FEF),
            (0x3001, 0xD7FF),
            (0xF900, 0xFDCF),
            (0xFDF0, 0xFFFD),
            (0x10000, 0xEFFFF)
        };
        CheckCharRange(ranges.Where(x => x.Item1 < 0x10000).ToArray(), XmlChar.IsNameStartChar);
        CheckCharRange(ranges.Where(x => x.Item1 < 0x10000).ToArray(), XmlChar.IsNameChar);
    }

    [TestMethod]
    public void TestNameChar()
    {
        // [4a] NameStartChar | "-" | "." | [0-9] | #xB7 | [#x0300-#x036F] | [#x203F-#x2040]
        // We don't test NameStartChar as it is already tested in TestNameStartChar
        var ranges = new (int, int)[]
        {
            ('-', '-'),
            ('.', '.'),
            ('0', '9'),
            (0xB7, 0xB7),
            (0x0300, 0x036F),
            (0x203F, 0x2040),
        };
        CheckCharRange(ranges, XmlChar.IsNameChar);
    }

    [TestMethod]
    public void TestEncodingDetection()
    {
        var xml = """<?xml version="1.0"?><root></root>""";
        var handler = new XmlReadPrintHandler() { Writer = new StringWriter() };
        XmlParser.Parse(xml, ref handler);
        var expecting = NormalizeNewLines(handler.Writer.ToString()!);

        foreach (var pair in new (Encoding, string)[]
                 {
                     (new UTF8Encoding(false), "UTF-8"),
                     (new UTF8Encoding(true), "UTF-8 BOM"),
                     (new UnicodeEncoding(false, false), "UTF-16"),
                     (new UnicodeEncoding(false, true), "UTF-16 BOM"),
                     (new UnicodeEncoding(true, false), "UTF-16 be"),
                     (new UnicodeEncoding(true, true), "UTF-16 be BOM"),
                     (new UTF32Encoding(false, false), "UTF-32"),
                     (new UTF32Encoding(false, true), "UTF-32 BOM"),
                     (new UTF32Encoding(true, false), "UTF-32 be"),
                     (new UTF32Encoding(true, true), "UTF-32 be BOM"),
                 })

        {
            var encoding = pair.Item1;
            var encodingName = pair.Item2;
            var preamble = encoding.GetPreamble();
            var bytesWithoutBom = encoding.GetBytes(xml);
            byte[] bytes = [..preamble, ..bytesWithoutBom];
            var stream = new MemoryStream(bytes);
            handler.Writer = new StringWriter();
            XmlParser.Parse(stream, ref handler);

            var result = NormalizeNewLines(handler.Writer.ToString()!);
            Assert.AreEqual(expecting, result, $"Error with encoding {encodingName}");
        }
    }

    [TestMethod]
    public void TestStreamReturningOneBytePerRead()
    {
        // A read of the first bytes of a multi-byte character decodes no character
        foreach (var xml in new[] { "<a>€€</a>", "<a/>€", "<a b=\"€𝄞\">𝄞x€</a>", $"<a>{new string('x', 20)}€{new string('y', 20)}</a>" })
        {
            var expecting = ParsePrint(xml);
            Assert.AreEqual(expecting, ParsePrint(new OneByteReadStream(Encoding.UTF8.GetBytes(xml))), xml);
        }
    }

    [TestMethod]
    public void TestStreamWithCharacterAcrossBufferBoundary()
    {
        // The stream is read by blocks of 16384 bytes: put each byte boundary of a multi-byte character at the end of a block
        foreach (var character in new[] { "€", "𝄞" })
        {
            var characterByteCount = Encoding.UTF8.GetByteCount(character);
            for (int bytesInFirstBlock = 1; bytesInFirstBlock < characterByteCount; bytesInFirstBlock++)
            {
                var xml = $"<a>{new string('x', 16384 - "<a>".Length - bytesInFirstBlock)}{character}</a>";
                var expecting = ParsePrint(xml);
                Assert.AreEqual(expecting, ParsePrint(new MemoryStream(Encoding.UTF8.GetBytes(xml))), $"{character} {bytesInFirstBlock}");
            }
        }
    }

    [TestMethod]
    public void TestStreamEndingWithIncompleteCharacter()
    {
        // The first two bytes of the three bytes of €
        byte[] bytes = [.. "<a/>"u8, 0xE2, 0x82];
        // The decoder replaces the incomplete character at the end of the stream
        var expecting = "BeginTag(1:2): a\nEndTagEmpty\nContent(1:5): \uFFFD";

        Assert.AreEqual(expecting, ParsePrint(new MemoryStream(bytes)));
        Assert.AreEqual(expecting, ParsePrint(new OneByteReadStream(bytes)));
    }

    [TestMethod]
    public void TestStreamEndingWithIncompleteCharacterAndStrictEncoding()
    {
        // XML 1.0 4.3.3: an encoding error is fatal, so a strict decoder throws when it is flushed at the end of the stream
        var options = new XmlParserOptions(new UTF8Encoding(false, true));
        byte[] bytes = [.. "<a/>"u8, 0xE2, 0x82];

        Assert.Throws<DecoderFallbackException>(() => ParsePrint(new MemoryStream(bytes), options));
        Assert.Throws<DecoderFallbackException>(() => ParsePrint(new OneByteReadStream(bytes), options));
    }

    [TestMethod]
    public void TestStreamReturningOneBytePerReadWithStrictEncoding()
    {
        // A read that ends inside a multi-byte character does not flush the decoder, so a strict decoder does not throw
        var options = new XmlParserOptions(new UTF8Encoding(false, true));
        var xml = "<a>€𝄞</a>";

        Assert.AreEqual(ParsePrint(xml), ParsePrint(new OneByteReadStream(Encoding.UTF8.GetBytes(xml)), options));
    }

    [TestMethod]
    public void TestDeclaredEncoding()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        foreach (var name in new[] { "windows-1250", "iso-8859-2", "ISO-8859-1", "us-ascii", "utf-8", "UTF-8", "shift_jis" })
        {
            var text = name switch { "shift_jis" => "\u65E5\u672C", "us-ascii" => "a", "ISO-8859-1" => "\u00E1", _ => "\u0159\u00E1" };
            foreach (var declaration in new[]
                     {
                         $"<?xml version=\"1.0\" encoding=\"{name}\"?>",
                         $"<?xml version='1.0'\r\n encoding = '{name}' standalone='yes' ?>",
                     })
            {
                // Longer than the buffer of the provider, so that the bytes read for the declaration are followed by others
                var xml = $"{declaration}<root a=\"{text}\">{string.Concat(Enumerable.Repeat(text, 20_000))}</root>";
                var bytes = Encoding.GetEncoding(name).GetBytes(xml);
                var expecting = ParsePrint(xml);
                Assert.AreEqual(expecting, ParsePrint(new MemoryStream(bytes)), declaration);
                Assert.AreEqual(expecting, ParsePrint(new OneByteReadStream(bytes)), $"One byte per read: {declaration}");
            }
        }
    }

    [TestMethod]
    public void TestGivenEncodingAndByteOrderMarkPrecedeDeclaredEncoding()
    {
        var xml = "<?xml version=\"1.0\" encoding=\"iso-8859-1\"?><root>\u0159</root>";
        var bytes = Encoding.UTF8.GetBytes(xml);
        var expecting = ParsePrint(xml);

        Assert.AreEqual(expecting, ParsePrint(new MemoryStream(bytes), new XmlParserOptions(Encoding.UTF8)));
        Assert.AreEqual(expecting, ParsePrint(new MemoryStream([0xEF, 0xBB, 0xBF, .. bytes])));
    }

    [TestMethod]
    public void TestUnsupportedDeclaredEncoding()
    {
        foreach (var name in new[] { "unknown", "utf-16", "utf-32" })
        {
            var xml = $"<?xml version=\"1.0\" encoding=\"{name}\"?><root/>";
            var exception = Assert.ThrowsExactly<XmlException>(
                () => XmlParser.Parse(new MemoryStream(Encoding.UTF8.GetBytes(xml)), new EmptyReadHandler()), name);

            Assert.Contains("Unsupported encoding", exception.Message);
            Assert.AreEqual(1, exception.LineNumber);
            Assert.AreEqual(30, exception.LinePosition);

            // A string is already decoded
            ParsePrint(xml);
        }
    }

    [TestMethod]
    public void TestInvalidValuesInXmlDeclaration()
    {
        foreach (var (attributes, message) in new[]
                 {
                     ("version=''", "version"), ("version='1.'", "version"), ("version='2.0'", "version"), ("version='1.0a'", "version"),
                     ("version='1.0' encoding=''", "encoding name"), ("version='1.0' encoding='8bit'", "encoding name"),
                     ("version='1.0' encoding='utf 8'", "encoding name"), ("version='1.0' encoding='utf-8\"'", "encoding name"),
                     ("version='1.0' standalone=''", "standalone"), ("version='1.0' standalone='YES'", "standalone"),
                 })
        {
            var xml = $"<?xml {attributes}?><root/>";
            var fromString = Assert.ThrowsExactly<XmlException>(() => XmlParser.Parse(xml, new EmptyReadHandler()), xml);
            var fromStream = Assert.ThrowsExactly<XmlException>(() => XmlParser.Parse(new MemoryStream(Encoding.UTF8.GetBytes(xml)), new EmptyReadHandler()), xml);

            Assert.Contains($"Invalid {message}", fromString.Message);
            Assert.AreEqual(fromString.Message, fromStream.Message);
            Assert.AreEqual(xml.LastIndexOf('=') + 2, fromString.LinePosition, xml);
        }
    }

    [TestMethod]
    public void TestProcessingInstructionWithEncodingIsNotXmlDeclaration()
    {
        var instruction = "<?xml-stylesheet version='1.0' encoding='iso-8859-1'?><root>\u0159</root>";
        foreach (var xml in new[] { instruction, $"<?xml version='1.0'?>{instruction}" })
        {
            Assert.AreEqual(ParsePrint(xml), ParsePrint(new MemoryStream(Encoding.UTF8.GetBytes(xml))), xml);
        }
    }

    [TestMethod]
    public void TestRejectInvalidBytes()
    {
        var options = new XmlParserOptions { RejectInvalidBytes = true };
        foreach (var (before, after) in new[]
                 {
                     ("<a>\n", "</a>"), ("<a b=\"", "\"/>"), ("<a", "/>"), ("<a><!--", "--></a>"), ("<a><![CDATA[", "]]></a>"), ("<a><?p ", "?></a>"),
                     ("<a>", ""), ($"<a>{new string('x', 50_000)}", "</a>"),
                 })
        {
            byte[] bytes = [.. Encoding.UTF8.GetBytes(before), 0xC5, .. Encoding.UTF8.GetBytes(after)];
            var exception = Assert.ThrowsExactly<XmlException>(() => XmlParser.Parse(new MemoryStream(bytes), new EmptyReadHandler(), options), before);

            var line = before.Count(c => c == '\n');
            Assert.AreEqual(line + 1, exception.LineNumber, before);
            Assert.AreEqual(before.Length - (before.LastIndexOf('\n') + 1) + 1, exception.LinePosition, before);
        }

        // U+FFFD itself is a valid character
        var xml = "<a b=\"\uFFFD\">\uFFFD\u0159</a>";
        Assert.AreEqual(ParsePrint(xml), ParsePrint(new MemoryStream(Encoding.UTF8.GetBytes(xml)), options));
    }

    [TestMethod]
    public void TestByteOrderMarkWithGivenEncoding()
    {
        foreach (var (encoding, encodingName) in new (Encoding, string)[]
                 {
                     (new UTF8Encoding(true), "UTF-8"),
                     (new UTF8Encoding(false), "UTF-8 without preamble"),
                     (new UnicodeEncoding(false, true), "UTF-16"),
                     (new UnicodeEncoding(true, false), "UTF-16 be without preamble"),
                     (new UTF32Encoding(false, true), "UTF-32"),
                     (new UTF32Encoding(true, false), "UTF-32 be without preamble"),
                 })
        {
            var options = new XmlParserOptions(encoding);
            var byteOrderMark = encoding.GetBytes("\uFEFF");
            foreach (var xml in new[] { """<?xml version="1.0"?><a/>""", "<a>x</a>" })
            {
                var expecting = ParsePrint(xml);
                var bytes = encoding.GetBytes(xml);
                Assert.AreEqual(expecting, ParsePrint(new MemoryStream([.. byteOrderMark, .. bytes]), options), $"{encodingName} with BOM: {xml}");
                Assert.AreEqual(expecting, ParsePrint(new OneByteReadStream([.. byteOrderMark, .. bytes]), options), $"{encodingName} with BOM, one byte per read: {xml}");
                Assert.AreEqual(expecting, ParsePrint(new MemoryStream(bytes), options), $"{encodingName} without BOM: {xml}");
            }
        }
    }

    [TestMethod]
    public void TestByteOrderMarkAfterShortDetectionRead()
    {
        // The detection of the encoding reads one byte, too few to see the UTF-8 byte order mark
        var xml = """<?xml version="1.0"?><a/>""";
        byte[] bytes = [0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes(xml)];
        Assert.AreEqual(ParsePrint(xml), ParsePrint(new OneByteReadStream(bytes)));
    }

    [TestMethod]
    public void TestEndOfLines()
    {
        // Check \r\n
        var handler = new XmlReadPrintHandler() { Writer = new StringWriter() };
        XmlParser.Parse(GetXml("\r\n"), ref handler);
        var result = NormalizeNewLines(handler.Writer.ToString()!);

        var expecting = """
                        XmlDeclaration(1:2): version="1.0" encoding="utf-8" standalone=""
                        Content(1:39): \n
                        Comment(2:5):  comment\n 
                        BeginTag(3:6): root
                        Attribute(4:1)-(4:6): attr="hello world"
                        Content(5:8): content\n
                        CData(6:10):  \n 
                        EndTag(7:7): root
                        """;
        expecting = NormalizeNewLines(expecting);
        Assert.AreEqual(expecting, result);

        // Check \r
        handler = new XmlReadPrintHandler() { Writer = new StringWriter() };
        XmlParser.Parse(GetXml("\r"), ref handler);
        result = NormalizeNewLines(handler.Writer.ToString()!);
        expecting = """
                    XmlDeclaration(1:2): version="1.0" encoding="utf-8" standalone=""
                    Content(1:39): \n
                    Comment(2:5):  comment\n 
                    BeginTag(3:6): root
                    Attribute(4:1)-(4:6): attr="hello world"
                    Content(5:8): content\n
                    CData(6:10):  \n 
                    EndTag(7:7): root
                    """;
        expecting = NormalizeNewLines(expecting);
        Assert.AreEqual(expecting, result);

        static string GetXml(string nl)
            => $"<?xml version=\"1.0\" encoding=\"utf-8\"?>{nl}<!-- comment{nl} --><root{nl}attr=\"hello{nl}world\">content{nl}<![CDATA[ {nl} ]]></root>";
    }

    [TestMethod]
    public void TestAttributeValueWhitespaceNormalization()
    {
        // XML 1.0 3.3.3: each literal tab, line feed, carriage return or \r\n is passed as a space, a character reference as its character.
        // 32 characters go through the vectorized attribute value loops before the tab.
        var block = "0123456789abcdef0123456789abcdef";
        var xml = $"<a b='x\r\ny\tz\nw&#xD;' c=\"1\r2&#x9;&#xA;&#xD;3\" d=\"{block}\t{block}\"/>";
        var expecting = NormalizeNewLines(
            $"""
             BeginTag(1:2): a
             Attribute(1:4)-(1:6): b="x y z w\r"
             Attribute(3:9)-(3:11): c="1 2\t\n\r3"
             Attribute(4:20)-(4:22): d="{block} {block}"
             EndTagEmpty
             """);

        Assert.AreEqual(expecting, ParsePrint(xml));
        Assert.AreEqual(expecting, ParsePrint(new MemoryStream(Encoding.UTF8.GetBytes(xml))));
    }

    [TestMethod]
    public void TestColumnAfterLongEndTag()
    {
        // A name of 40 characters goes through the vectorized end tag comparison
        var name = new string('n', 40);
        var xml = $"<a><{name}></{name}><b/></a>";
        var expecting = $"""
                         BeginTag(1:2): a
                         BeginTag(1:5): {name}
                         EndTag(1:48): {name}
                         BeginTag(1:90): b
                         EndTagEmpty
                         EndTag(1:95): a
                         """;
        expecting = NormalizeNewLines(expecting);

        var handler = new XmlReadPrintHandler() { Writer = new StringWriter() };
        XmlParser.Parse(xml, ref handler);
        Assert.AreEqual(expecting, NormalizeNewLines(handler.Writer.ToString()!));

        handler.Writer = new StringWriter();
        XmlParser.Parse(new MemoryStream(Encoding.UTF8.GetBytes(xml)), ref handler);
        Assert.AreEqual(expecting, NormalizeNewLines(handler.Writer.ToString()!));
    }

    [TestMethod]
    public void TestLongAttributeValueAndTextGrowBuffer()
    {
        // 1000 characters are more than the first buffer of the parser, so the vectorized appends grow it several times
        var value = string.Concat(Enumerable.Range(0, 100).Select(i => $"value{i:D5}"));
        var text = string.Concat(Enumerable.Range(0, 100).Select(i => $"text{i:D6}"));
        var xml = $"<a b=\"{value}\">{text}</a>";
        var expecting = $"""
                         BeginTag(1:2): a
                         Attribute(1:4)-(1:6): b="{value}"
                         Content(1:1009): {text}
                         EndTag(1:2011): a
                         """;
        expecting = NormalizeNewLines(expecting);

        var handler = new XmlReadPrintHandler() { Writer = new StringWriter() };
        XmlParser.Parse(xml, ref handler);
        Assert.AreEqual(expecting, NormalizeNewLines(handler.Writer.ToString()!));

        handler.Writer = new StringWriter();
        XmlParser.Parse(new MemoryStream(Encoding.UTF8.GetBytes(xml)), ref handler);
        Assert.AreEqual(expecting, NormalizeNewLines(handler.Writer.ToString()!));
    }

    [TestMethod]
    public void TestLongTextGrowsBuffer()
    {
        // Text only goes through the 128-bit appends, which grow the first buffer of the parser
        var text = new string('x', 256);
        AssertParsePrint($"<a>{text}</a>", new XmlParserOptions(), $"""
            BeginTag(1:2): a
            Content(1:4): {text}
            EndTag(1:262): a
            """);
    }

    [TestMethod]
    public void TestSurrogateCharacterReferenceAtEndOfInput()
    {
        // The reference is reported as an invalid character before the missing semicolon
        AssertParsePrint("<a>&#xD800", new XmlParserOptions(), """
            BeginTag(1:2): a
            Error(1:5): Invalid character found
            """);
    }

    [TestMethod]
    public void TestInvalidCharacterInContent()
    {
        var handler = new XmlReadPrintHandler() { Writer = new StringWriter() };
        var xml = "<?xml version=\"1.0\" encoding=\"utf-8\"?><root>\x00;</root>";
        XmlParser.Parse(xml, ref handler);
        var result = NormalizeNewLines(handler.Writer.ToString()!);
        var expecting = """
                        XmlDeclaration(1:2): version="1.0" encoding="utf-8" standalone=""
                        BeginTag(1:40): root
                        Error(1:45): Invalid character found
                        """;
        expecting = NormalizeNewLines(expecting);
        Assert.AreEqual(expecting, result);
    }

    [TestMethod]
    public void TestInvalidCharacterInName()
    {
        var handler = new XmlReadPrintHandler() { Writer = new StringWriter() };
        Span<char> xml = stackalloc char[] { '<', (char)0xD800, (char)0x1, 'o', 't', '>', '<', '/', 'r', 'o', 'o', 't', '>' };

        XmlParser.Parse(xml.ToString(), ref handler);
        var result = NormalizeNewLines(handler.Writer.ToString()!);
        var expecting = """
                        Error(1:2): Invalid character found. Expecting a low surrogate
                        """;
        expecting = NormalizeNewLines(expecting);
        Assert.AreEqual(expecting, result);
    }

    [TestMethod]
    public void TestClassHandler()
    {
        // This is just used for coverage
        var handler = new EmptyReadHandler()
        {
            Writer = new StringWriter()
        };
        XmlParser.Parse("<?xml version=\"1.0\"?>", handler);
        var result = NormalizeNewLines(handler.Writer.ToString()!);
        var expecting = "XmlDeclaration(1:2): version=\"1.0\" encoding=\"\" standalone=\"\"";
        Assert.AreEqual(expecting, result);

        handler.Writer = new StringWriter();
        XmlParser.Parse(new MemoryStream(Encoding.UTF8.GetBytes("<?xml version=\"1.0\"?>")), handler);
        result = NormalizeNewLines(handler.Writer.ToString()!);
        Assert.AreEqual(expecting, result);
    }

    [TestMethod]
    public void TestInvalidSurrogate()
    {
        var handler = new XmlReadPrintHandler() { Writer = new StringWriter() };
        Span<char> xml = stackalloc char[] { (char)0xD800 };

        XmlParser.Parse(xml.ToString(), ref handler);
        var result = NormalizeNewLines(handler.Writer.ToString()!);
        var expecting = """
                        Error(1:1): Invalid end of XML stream
                        """;
        expecting = NormalizeNewLines(expecting);
        Assert.AreEqual(expecting, result);
    }

    [TestMethod]
    public void TestInvalidSurrogate2()
    {
        var handler = new XmlReadPrintHandler() { Writer = new StringWriter() };
        Span<char> xml = stackalloc char[] { (char)0xD800, (char)0x0001 };

        XmlParser.Parse(xml.ToString(), ref handler);
        var result = NormalizeNewLines(handler.Writer.ToString()!);
        var expecting = """
                        Error(1:1): Invalid character found. Expecting a low surrogate
                        """;
        expecting = NormalizeNewLines(expecting);
        Assert.AreEqual(expecting, result);
    }

    [TestMethod]
    public void TestColumnCountsSurrogatePairAsOneColumn()
    {
        // 𝄞 (U+1D11E) and 𐀀 (U+10000) are each one surrogate pair
        var xml = "<a>𝄞<b c=\"𝄞\" d=\"\"/><!--𝄞--><![CDATA[𝄞]]><𐀀></𐀀><e/></a>";
        var expecting = """
                        BeginTag(1:2): a
                        Content(1:4): 𝄞
                        BeginTag(1:6): b
                        Attribute(1:8)-(1:10): c="𝄞"
                        Attribute(1:14)-(1:16): d=""
                        EndTagEmpty
                        Comment(1:24): 𝄞
                        CData(1:37): 𝄞
                        BeginTag(1:42): 𐀀
                        EndTag(1:46): 𐀀
                        BeginTag(1:49): e
                        EndTagEmpty
                        EndTag(1:54): a
                        """;
        expecting = NormalizeNewLines(expecting);

        var handler = new XmlReadPrintHandler() { Writer = new StringWriter() };
        XmlParser.Parse(xml, ref handler);
        Assert.AreEqual(expecting, NormalizeNewLines(handler.Writer.ToString()!));

        handler.Writer = new StringWriter();
        XmlParser.Parse(new MemoryStream(Encoding.UTF8.GetBytes(xml)), ref handler);
        Assert.AreEqual(expecting, NormalizeNewLines(handler.Writer.ToString()!));
    }

    [TestMethod]
    public void TestColumnAfterEndTagWithSurrogatePair()
    {
        // Names of 16 or more characters go through the vectorized end tag comparison
        foreach (var name in new[] { "𐀀", new string('n', 15) + "𐀀", "𐀀" + new string('n', 30), new string('n', 20) + "𐀀" + new string('n', 20) })
        {
            var xml = $"<a><{name}></{name}><b/></a>";
            var nameColumns = name.EnumerateRunes().Count();
            var expecting = $"""
                             BeginTag(1:2): a
                             BeginTag(1:5): {name}
                             EndTag(1:{8 + nameColumns}): {name}
                             BeginTag(1:{10 + 2 * nameColumns}): b
                             EndTagEmpty
                             EndTag(1:{15 + 2 * nameColumns}): a
                             """;
            expecting = NormalizeNewLines(expecting);

            var handler = new XmlReadPrintHandler() { Writer = new StringWriter() };
            XmlParser.Parse(xml, ref handler);
            Assert.AreEqual(expecting, NormalizeNewLines(handler.Writer.ToString()!), name);

            handler.Writer = new StringWriter();
            XmlParser.Parse(new MemoryStream(Encoding.UTF8.GetBytes(xml)), ref handler);
            Assert.AreEqual(expecting, NormalizeNewLines(handler.Writer.ToString()!), name);
        }
    }

    [TestMethod]
    public void TestEndOfStreamInEndTagWithSurrogatePair()
    {
        var handler = new XmlReadPrintHandler() { Writer = new StringWriter() };
        XmlParser.Parse("<a𝄞b></a𝄞", ref handler);
        var expecting = """
                        BeginTag(1:2): a𝄞b
                        Error(1:10): Invalid end of XML stream
                        """;
        Assert.AreEqual(NormalizeNewLines(expecting), NormalizeNewLines(handler.Writer.ToString()!));
    }

    [TestMethod]
    public void TestCharacterReferenceToCarriageReturnIsNotNormalized()
    {
        var xml = "<a>1\r\n2\r3&#xD;&#xD;&#xA;</a>";
        var expecting = """
                        BeginTag(1:2): a
                        Content(1:4): 1\n2\n3\r\r\n
                        EndTag(3:19): a
                        """;

        var handler = new XmlReadPrintHandler() { Writer = new StringWriter() };
        XmlParser.Parse(xml, ref handler);
        Assert.AreEqual(NormalizeNewLines(expecting), NormalizeNewLines(handler.Writer.ToString()!));

        handler.Writer = new StringWriter();
        XmlParser.Parse(new MemoryStream(Encoding.UTF8.GetBytes(xml)), ref handler);
        Assert.AreEqual(NormalizeNewLines(expecting), NormalizeNewLines(handler.Writer.ToString()!));
    }

    [TestMethod]
    public void TestEndOfStreamAfterClosingBrackets()
    {
        foreach (var text in new[] { "]", "]]", "x]" })
        {
            var xml = $"<a>{text}";
            var expecting = $"""
                             BeginTag(1:2): a
                             Content(1:4): {text}
                             Error(1:{4 + text.Length}): Invalid tag a not closed at the end of the document.
                             """;

            var handler = new XmlReadPrintHandler() { Writer = new StringWriter() };
            XmlParser.Parse(xml, ref handler);
            Assert.AreEqual(NormalizeNewLines(expecting), NormalizeNewLines(handler.Writer.ToString()!), xml);

            handler.Writer = new StringWriter();
            XmlParser.Parse(new MemoryStream(Encoding.UTF8.GetBytes(xml)), ref handler);
            Assert.AreEqual(NormalizeNewLines(expecting), NormalizeNewLines(handler.Writer.ToString()!), xml);
        }
    }

    [TestMethod]
    public void TestRejectFragments()
    {
        var options = new XmlParserOptions { RejectFragments = true };
        var cases = new (string Xml, string Expecting)[]
        {
            ("<a/><b/>", """
                BeginTag(1:2): a
                EndTagEmpty
                Error(1:6): Invalid begin tag. A document has only one root element
                """),
            ("", "Error(1:1): Invalid document. Expecting a root element"),
            ("<!--c--> \n", """
                Comment(1:5): c
                Content(1:9):  \n
                Error(2:1): Invalid document. Expecting a root element
                """),
            ("\r", """
                Content(1:1): \n
                Error(2:1): Invalid document. Expecting a root element
                """),
            ("x<a/>", "Error(1:1): Invalid text outside the root element. Only whitespace is allowed"),
            ("<a/> x", """
                BeginTag(1:2): a
                EndTagEmpty
                Error(1:6): Invalid text outside the root element. Only whitespace is allowed
                """),
            ("<a/>\r\n  x", """
                BeginTag(1:2): a
                EndTagEmpty
                Error(2:3): Invalid text outside the root element. Only whitespace is allowed
                """),
            ("<a/>x\r", """
                BeginTag(1:2): a
                EndTagEmpty
                Error(1:5): Invalid text outside the root element. Only whitespace is allowed
                """),
            ("<a/>&#32;", """
                BeginTag(1:2): a
                EndTagEmpty
                Error(1:5): Invalid text outside the root element. Only whitespace is allowed
                """),
            ("<a/> \n&amp;", """
                BeginTag(1:2): a
                EndTagEmpty
                Content(1:5):  \n
                Error(2:1): Invalid text outside the root element. Only whitespace is allowed
                """),
            ("<a/>x\r\n&amp;", """
                BeginTag(1:2): a
                EndTagEmpty
                Error(1:5): Invalid text outside the root element. Only whitespace is allowed
                """),
            ("<a/><![CDATA[x]]>", """
                BeginTag(1:2): a
                EndTagEmpty
                Error(1:5): Invalid text outside the root element. Only whitespace is allowed
                """),
            ("<?xml version=\"1.0\"?>\n<!--c--><a><b/>x<![CDATA[y]]>&amp;</a>\n<!--d--><?pi?>\n", """
                XmlDeclaration(1:2): version="1.0" encoding="" standalone=""
                Content(1:22): \n
                Comment(2:5): c
                BeginTag(2:10): a
                BeginTag(2:13): b
                EndTagEmpty
                Content(2:16): x
                CData(2:26): y
                Content(2:30): &
                EndTag(2:37): a
                Content(2:39): \n
                Comment(3:5): d
                Content(3:15): \n
                """),
        };

        foreach (var (xml, expecting) in cases)
        {
            AssertParsePrint(xml, options, expecting);
        }
    }

    [TestMethod]
    public void TestRejectFragmentsWithIgnoredDocumentTypeDeclaration()
    {
        var options = new XmlParserOptions { RejectFragments = true, IgnoreDtd = true };
        AssertParsePrint("<!DOCTYPE a>\n<a/>", options, """
            Content(1:13): \n
            BeginTag(2:2): a
            EndTagEmpty
            """);
        AssertParsePrint("<!DOCTYPE a>", options, "Error(1:13): Invalid document. Expecting a root element");
        AssertParsePrint("<a/><!DOCTYPE a>", options, """
            BeginTag(1:2): a
            EndTagEmpty
            Error(1:7): Invalid document type declaration
            """);
    }

    [TestMethod]
    public void TestFragmentsAreAcceptedByDefault()
    {
        var handler = new XmlReadPrintHandler() { Writer = new StringWriter() };
        XmlParser.Parse("x<a/><b/>", ref handler);
        var expecting = """
                        Content(1:1): x
                        BeginTag(1:3): a
                        EndTagEmpty
                        BeginTag(1:7): b
                        EndTagEmpty
                        """;
        Assert.AreEqual(NormalizeNewLines(expecting), NormalizeNewLines(handler.Writer.ToString()!));
    }

    [TestMethod]
    public void TestEndOfStreamAfterCarriageReturn()
    {
        AssertParsePrint("<a>x\r", new XmlParserOptions(), """
            BeginTag(1:2): a
            Content(1:4): x\n
            Error(2:1): Invalid tag a not closed at the end of the document.
            """);
        AssertParsePrint("<a/>\r", new XmlParserOptions(), """
            BeginTag(1:2): a
            EndTagEmpty
            Content(1:5): \n
            """);
    }

    [TestMethod]
    public void TestEndOfStreamAfterCarriageReturnInMarkup()
    {
        AssertParsePrint("<a\r", new XmlParserOptions(), """
            BeginTag(1:2): a
            Error(2:1): Invalid end of XML stream
            """);

        // The input ends right after a line end inside each construct: \r reports the same events and error as \n.
        var dtd = new XmlParserOptions { IgnoreDtd = true };
        var cases = new (string Xml, XmlParserOptions Options)[]
        {
            ("<a", new XmlParserOptions()),
            ("<a b=\"x", new XmlParserOptions()),
            ("<a><![CDATA[x", new XmlParserOptions()),
            ("<a><!--x", new XmlParserOptions()),
            ("<a><?pi x", new XmlParserOptions()),
            ("<!DOCTYPE a SYSTEM \"x", dtd),
            ("<!DOCTYPE a [", dtd),
            ("<!DOCTYPE a [<!ELEMENT a", dtd),
            ("<!DOCTYPE a [<!--x", dtd),
        };

        foreach (var (xml, options) in cases)
        {
            var handler = new XmlReadPrintHandler() { Writer = new StringWriter() };
            XmlParser.Parse(xml + "\n", ref handler, options);
            var expecting = handler.Writer.ToString()!;
            StringAssert.Contains(expecting, "Error(2:1)", xml);
            AssertParsePrint(xml + "\r", options, expecting);
        }
    }

    /// <summary>
    /// Checks the events of <paramref name="xml"/> from a string, a stream, and a stream that returns one byte per read.
    /// </summary>
    private static void AssertParsePrint(string xml, XmlParserOptions options, string expecting)
    {
        expecting = NormalizeNewLines(expecting);
        var handler = new XmlReadPrintHandler() { Writer = new StringWriter() };
        XmlParser.Parse(xml, ref handler, options);
        Assert.AreEqual(expecting, NormalizeNewLines(handler.Writer.ToString()!), xml);

        var bytes = Encoding.UTF8.GetBytes(xml);
        Assert.AreEqual(expecting, ParsePrint(new MemoryStream(bytes), options), $"stream: {xml}");
        Assert.AreEqual(expecting, ParsePrint(new OneByteReadStream(bytes), options), $"one byte per read: {xml}");
    }

    [TestMethod]
    public void TestSpansStayValidAfterTheBufferGrows()
    {
        // A long value grows the buffer, which returns the previous buffer to the pool.
        // The name of the attribute and the version of the declaration were in the previous buffer.
        var longValue = new string('v', 300);
        var declaration = $"<?xml version=\"1.0\" encoding=\"{longValue}\"?><e/>";
        var attribute = $"<e payload=\"{longValue}\"/>";

        // The encoding fills the first buffer (128 characters) with the version and its name, so the name of standalone
        // grows the buffer. A name of 127 characters fits in the first buffer, but not with its length after it.
        var encoding = new string('x', 128 - "1.0".Length - "encoding".Length - "stand".Length);
        var standalone = $"<?xml version=\"1.0\" encoding=\"{encoding}\" standalone=\"yes\"?><e/>";
        var tagName = new string('n', 127);
        var tag = $"<{tagName}/>";

        // Hold the buffer that the pool keeps for this thread, so that the buffer that the parser returns
        // is the next one that the nested parse rents.
        var held = System.Buffers.ArrayPool<char>.Shared.Rent(128);
        try
        {
            foreach (var fromStream in new[] { false, true })
            {
                var handler = new NestedParseHandler();
                Parse(declaration, ref handler, fromStream);
                Assert.AreEqual("1.0", handler.Version, $"stream: {fromStream}");

                handler = new NestedParseHandler();
                Parse(attribute, ref handler, fromStream);
                Assert.AreEqual("payload", handler.AttributeName, $"stream: {fromStream}");

                handler = new NestedParseHandler();
                Parse(standalone, ref handler, fromStream);
                Assert.AreEqual("1.0", handler.Version, $"stream: {fromStream}");
                Assert.AreEqual(encoding, handler.Encoding, $"stream: {fromStream}");

                handler = new NestedParseHandler();
                Parse(tag, ref handler, fromStream);
                Assert.AreEqual(tagName, handler.BeginTagName, $"stream: {fromStream}");
            }
        }
        finally
        {
            System.Buffers.ArrayPool<char>.Shared.Return(held);
        }

        static void Parse(string xml, ref NestedParseHandler handler, bool fromStream)
        {
            if (fromStream)
                // The encodings in the declarations do not exist, so the encoding is given
                XmlParser.Parse(new MemoryStream(Encoding.UTF8.GetBytes(xml)), ref handler, new XmlParserOptions(Encoding.UTF8));
            else
                XmlParser.Parse(xml, ref handler);
        }
    }

    [TestMethod]
    public void TestDeclarationEncodingStaysValidAfterSlicedVersion()
    {
        // With the version in the input, the encoding fits in the buffer but the standalone name does not.
        var version = "1." + new string('0', 2 * MinSliceLength);
        var encoding = new string('x', MinSliceLength - "encoding".Length);
        var xml = $"<?xml version=\"{version}\" encoding=\"{encoding}\" standalone=\"yes\"?><e/>";
        var expected = $"""
                        XmlDeclaration(version="{version}", encoding="{encoding}", standalone="yes")
                        BeginTag(e)
                        EndTagEmpty
                        """;
        Assert.AreEqual(NormalizeNewLines(expected), ParseEvents(xml));
    }

    /// <summary>
    /// Parses another document before it reads the spans of a declaration, a tag or an attribute.
    /// </summary>
    private struct NestedParseHandler : IXmlReadHandler
    {
        public string? Version;
        public string? Encoding;
        public string? BeginTagName;
        public string? AttributeName;

        public void OnBeginTag(ReadOnlySpan<char> name, int line, int column)
        {
            ParseOther(name.Length);
            BeginTagName = name.ToString();
        }

        public void OnXmlDeclaration(ReadOnlySpan<char> version, ReadOnlySpan<char> encoding, ReadOnlySpan<char> standalone, int line, int column)
        {
            ParseOther();
            Version = version.ToString();
            Encoding = encoding.ToString();
        }

        public void OnAttribute(ReadOnlySpan<char> name, ReadOnlySpan<char> value, int nameLine, int nameColumn, int valueLine, int valueColumn)
        {
            ParseOther();
            AttributeName = name.ToString();
        }

        public void OnError(string message, int line, int column) => Assert.Fail(message);

        private static void ParseOther(int nameLength = 100)
        {
            var handler = new XmlReadPrintHandler() { Writer = TextWriter.Null };
            XmlParser.Parse($"<{new string('z', nameLength)}/>", ref handler);
        }
    }

    /// <summary>
    /// A content of a string input of twice this length does not fit in the buffer of the parser, which does not grow for it
    /// when the content is a text, a CDATA section, a comment or an attribute value.
    /// </summary>
    private const int MinSliceLength = XmlParserInternal<SliceHandler, StringCharProvider>.MinSliceLength;

    [TestMethod]
    public void TestStringInputLongContentIsSliceOfInput()
    {
        var run = new string('t', 3 * MinSliceLength);
        var xml = $"<!--{run}--><root a=\"{run}\" b='{run}'>{run}<![CDATA[{run}]]></root>{run}<?pi {run}?>";
        var handler = new SliceHandler(xml);
        XmlParser.Parse(xml, handler);

        // The data of a processing instruction is always in the buffer
        AssertSources(["Comment:input", "Attribute:input", "Attribute:input", "Text:input", "CData:input", "Text:input", "PI:copy"], handler);
        AssertSameEventsAsStream(xml, handler);
    }

    [TestMethod]
    // A character that the parser takes alone, and that is the same in the input, keeps the slice
    [DataRow("<root>{0}\n{0}\U0001F600{0}]{0}</root>", "Text:input")]
    [DataRow("<root a=\"{0}\U0001F600{0}'{0}\"/>", "Attribute:input")]
    [DataRow("<root><![CDATA[{0}]]{0}]{0}\n{0}]]]></root>", "CData:input")]
    [DataRow("<!--{0}-{0}\n{0}--><root/>", "Comment:input")]
    [DataRow("<?pi {0}?{0}\r\n{0}\r{0}??><root/>", "PI:copy")]
    // The parser reads an attribute value one character at a time after the first character that it takes alone,
    // and a slice starts with characters that it reads together
    [DataRow("<root a=\"\U0001F600{0}\"/>", "Attribute:copy")]
    // A reference or a normalized line end changes the content
    [DataRow("<root>{0}&amp;{0}</root>", "Text:copy")]
    [DataRow("<root>{0}&#x41;{0}</root>", "Text:copy")]
    [DataRow("<root>{0}&#x1F600;{0}</root>", "Text:copy")]
    [DataRow("<root>{0}\r\n{0}</root>", "Text:copy")]
    [DataRow("<root>{0}\r{0}</root>", "Text:copy")]
    [DataRow("<root/>{0}&lt;{0}", "Text:copy")]
    [DataRow("<root a=\"{0}&quot;{0}\"/>", "Attribute:copy")]
    [DataRow("<root a='{0}\n{0}'/>", "Attribute:copy")]
    [DataRow("<root a='{0}\t{0}'/>", "Attribute:copy")]
    [DataRow("<root><![CDATA[{0}\r\n{0}]]></root>", "CData:copy")]
    [DataRow("<!--{0}\r{0}--><root/>", "Comment:copy")]
    // Also when the decoded character is the same as the first character of the reference, and the content ends there
    [DataRow("<root>{0}&amp;</root>", "Text:copy")]
    [DataRow("<root>{0}&#38;</root>", "Text:copy")]
    public void TestStringInputLongContentChangesToCopy(string format, string expected)
    {
        var xml = string.Format(format, new string('x', 2 * MinSliceLength));
        var handler = new SliceHandler(xml);
        XmlParser.Parse(xml, handler);
        AssertSources([expected], handler);
        AssertSameEventsAsStream(xml, handler);
    }

    /// <summary>
    /// Content that the parser changes, that it takes one character at a time, or that ends a content, also with an error.
    /// </summary>
    private static readonly string[] ContentParts =
    [
        "", "\n", "\r", "\r\n", "\t", "&amp;", "&#38;", "&lt;", "&#x41;", "&#x1F600;", "\U0001F600", "\u00E9",
        "]", "]]", "]]]", "]]>", "-", "--", "?", "??", "?>", "'", "\"", "&", "<", "\uFFFF",
    ];

    [TestMethod]
    public void TestStringInputContentAroundBufferLimit()
    {
        // Each part comes before, at and after the place where the buffer is full
        var parts = ContentParts;

        // The buffer has a power of two as length. It is full with a content that is long enough to become a slice
        // when its length is twice the minimum length of a slice.
        const int bufferLength = 2 * MinSliceLength;
        string[] documents =
        [
            "{0}<a/>", "<a/>{0}", "<a>{0}</a>", "<abc><de f='1'>{0}</de></abc>", "<a b=\"{0}\"/>", "<a bcd='{0}'/>",
            "<a><![CDATA[{0}]]></a>", "<a><!--{0}--></a>", "<?pi {0}?><a/>", "<?xml version=\"1.0\" encoding=\"{0}\"?><a/>",
        ];

        var middle = new string('y', 40);
        foreach (var document in documents)
        {
            foreach (var part in parts)
            {
                for (var start = bufferLength - 48; start <= bufferLength + 4; start++)
                {
                    // A surrogate pair at the start moves the vectors that the parser reads
                    var lead = start % 2 == 0 ? "" : "\U0001F600";
                    var xml = string.Format(document, $"{lead}{new string('x', start)}{part}{middle}{part}zzzz");
                    var handler = new SliceHandler(xml);
                    XmlParser.Parse(xml, handler);
                    AssertSameEventsAsStream(xml, handler, $"{document} with {part.Length} characters after {start}");
                }
            }
        }
    }

    [TestMethod]
    public void TestStringInputLongNamesAndLongContent()
    {
        // A name is always in the buffer, also when it is the same as the content before it, which was a slice of the input.
        // The parser reads the name of the second character one character at a time.
        foreach (var c in new[] { 'c', '\u00E9' })
        {
            // The buffer grows for a name, so each content is longer than the buffer after the names
            var run = new string(c, 10 * MinSliceLength);
            var name = new string(c, 3 * MinSliceLength);
            var xml = $"<a b=\"{run}\" {name}=\"{run}\">{run}<{name} {name}='{run}'>{run}</{name}>{run}<?{name} {run}?></a>";
            var handler = new SliceHandler(xml);
            XmlParser.Parse(xml, handler);

            AssertSources(["Attribute:input", "Attribute:input", "Text:input", "Attribute:input", "Text:input", "Text:input", "PI:copy"], handler);
            AssertSameEventsAsStream(xml, handler);
        }
    }

    [TestMethod]
    public void TestStringInputRandomLongContents()
    {
        string[] formats = ["{0}", "<e a=\"{0}\" b='{0}'>", "</e>", "<![CDATA[{0}]]>", "<!--{0}-->", "<?pi {0}?>"];
        var random = new Random(19);
        var builder = new StringBuilder();
        for (var i = 0; i < 400; i++)
        {
            builder.Clear().Append("<r>");
            var count = random.Next(1, 10);
            for (var j = 0; j < count; j++)
            {
                // A content is one to three runs, mostly with no part between them, of a length near the lengths where the parser decides
                var content = new StringBuilder();
                for (var k = random.Next(1, 4); k > 0; k--)
                {
                    var length = random.Next(5) switch
                    {
                        0 => random.Next(20),
                        1 => MinSliceLength + random.Next(-20, 20),
                        2 => 2 * MinSliceLength + random.Next(-20, 20),
                        3 => random.Next(6 * MinSliceLength),
                        _ => random.Next(200),
                    };
                    content.Append((char)('a' + random.Next(26)), length);
                    content.Append(random.Next(3) == 0 ? ContentParts[random.Next(ContentParts.Length)] : "");
                }

                builder.Append(formats[random.Next(formats.Length)].Replace("{0}", content.ToString()));
            }

            var xml = builder.Append("</r>").ToString();
            var handler = new SliceHandler(xml);
            XmlParser.Parse(xml, handler);
            AssertSameEventsAsStream(xml, handler, $"Document {i}");
        }
    }

    [TestMethod]
    public void TestStringInputShortContentInDeepElements()
    {
        // The names of the open elements fill the buffer. It grows for a short content, and a long content is still a slice.
        var names = Enumerable.Range(0, 50).Select(i => new string((char)('a' + i % 26), 1000)).ToArray();
        var shortRun = new string('s', 200);
        var longRun = new string('l', 4 * MinSliceLength);
        var xml = string.Concat(names.Select(name => $"<{name} a='{shortRun}'>{shortRun}"))
                  + $"<e a='{longRun}'>{longRun}</e>{shortRun}"
                  + string.Concat(names.Reverse().Select(name => $"</{name}>"));
        var handler = new SliceHandler(xml);
        XmlParser.Parse(xml, handler);

        Assert.AreEqual(103, handler.Sources.Count);
        AssertSources(["Attribute:input", "Text:input"], handler, handler.Sources.Skip(100).Take(2));
        Assert.IsFalse(handler.Sources.Take(100).Append(handler.Sources[102]).Any(source => source.EndsWith(":input", StringComparison.Ordinal)));
        AssertSameEventsAsStream(xml, handler);
    }

    [TestMethod]
    public void TestStringInputLongTextOutsideRootElement()
    {
        var spaces = new string(' ', 2 * MinSliceLength);
        var options = new XmlParserOptions { RejectFragments = true };
        foreach (var xml in new[] { $"<a/>{spaces}\n{spaces}", $"<a/>{spaces}\n{spaces}x", $"{spaces}\n {spaces}x<a/>", $"<a/>{spaces}&amp;" })
        {
            var handler = new SliceHandler(xml);
            XmlParser.Parse(xml, handler, options);

            var streamHandler = new SliceHandler(xml);
            XmlParser.Parse(new MemoryStream(Encoding.UTF8.GetBytes(xml)), streamHandler, options);
            AssertLines(streamHandler.Events, handler.Events);
        }
    }

    [TestMethod]
    public void TestStringInputLongContentDoesNotGrowBuffer()
    {
        if (!Vector128.IsHardwareAccelerated)
        {
            Assert.Inconclusive("A slice of the input starts with characters that the parser reads together.");
        }

        const int length = 2_000_000;
        var run = new string('x', length);
        foreach (var format in new[] { "<a>{0}</a>", "<a b=\"{0}\"/>", "<a><![CDATA[{0}]]></a>", "<a><!--{0}--></a>" })
        {
            var xml = string.Format(format, run);

            // Compile the parser code first, so that the measure has only the allocations of the parse
            var handler = new SkipHandler();
            XmlParser.Parse(string.Format(format, "x"), ref handler);

            var allocated = GC.GetAllocatedBytesForCurrentThread();
            XmlParser.Parse(xml, ref handler);
            allocated = GC.GetAllocatedBytesForCurrentThread() - allocated;

            // The buffer does not grow for the content: the pool gives at most the buffers up to twice the minimum length of a slice
            Assert.IsTrue(allocated < 16L * MinSliceLength * sizeof(char), $"{format}: the parse allocated {allocated} bytes for a content of {(long)length * sizeof(char)} bytes.");
        }
    }

    private static void AssertSameEventsAsStream(string xml, SliceHandler stringHandler, string? message = null)
    {
        var streamHandler = new SliceHandler(xml);
        XmlParser.Parse(new MemoryStream(Encoding.UTF8.GetBytes(xml)), streamHandler);
        AssertLines(streamHandler.Events, stringHandler.Events, message);
    }

    /// <summary>
    /// Checks which contents point into the input string. A slice of the input starts with characters that the parser
    /// reads together, so without hardware acceleration each content is in the buffer.
    /// </summary>
    private static void AssertSources(string[] expected, SliceHandler handler, IEnumerable<string>? actual = null)
    {
        if (!Vector128.IsHardwareAccelerated)
        {
            expected = expected.Select(source => source.Replace(":input", ":copy")).ToArray();
        }

        AssertLines(expected, actual ?? handler.Sources);
    }

    private static void AssertLines(IEnumerable<string> expected, IEnumerable<string> actual, string? message = null)
        => Assert.AreEqual(string.Join("\n", expected), string.Join("\n", actual), message);

    private struct SkipHandler : IXmlReadHandler
    {
    }

    /// <summary>
    /// Records the events of a parse with the length and a hash of each content, and if the content points into the input string.
    /// </summary>
    private sealed class SliceHandler(string input) : IXmlReadHandler
    {
        public List<string> Events { get; } = [];

        public List<string> Sources { get; } = [];

        public void OnXmlDeclaration(ReadOnlySpan<char> version, ReadOnlySpan<char> encoding, ReadOnlySpan<char> standalone, int line, int column)
        {
            Events.Add($"XmlDeclaration({line}:{column}) {version} {Describe(encoding)} {standalone}");
        }

        public void OnBeginTag(ReadOnlySpan<char> name, int line, int column)
            => Events.Add($"BeginTag({line}:{column}) {Describe(name)}");

        public void OnEndTagEmpty()
            => Events.Add("EndTagEmpty");

        public void OnEndTag(ReadOnlySpan<char> name, int line, int column)
            => Events.Add($"EndTag({line}:{column}) {Describe(name)}");

        public void OnProcessingInstruction(ReadOnlySpan<char> target, ReadOnlySpan<char> data, int line, int column)
            => Add("PI", $"({line}:{column}) {Describe(target)}", data);

        public void OnAttribute(ReadOnlySpan<char> name, ReadOnlySpan<char> value, int nameLine, int nameColumn, int valueLine, int valueColumn)
            => Add("Attribute", $"({nameLine}:{nameColumn})-({valueLine}:{valueColumn}) {Describe(name)}", value);

        public void OnText(ReadOnlySpan<char> text, int line, int column)
            => Add("Text", $"({line}:{column})", text);

        public void OnComment(ReadOnlySpan<char> comment, int line, int column)
            => Add("Comment", $"({line}:{column})", comment);

        public void OnCData(ReadOnlySpan<char> cdata, int line, int column)
            => Add("CData", $"({line}:{column})", cdata);

        public void OnError(string message, int line, int column)
            => Events.Add($"Error({line}:{column}) {message}");

        private void Add(string kind, string position, ReadOnlySpan<char> content)
        {
            Events.Add($"{kind}{position} {Describe(content)}");
            Sources.Add($"{kind}:{(content.Overlaps(input.AsSpan()) ? "input" : "copy")}");
        }

        private static string Describe(ReadOnlySpan<char> content)
            => content.Length <= 16 ? content.ToString() : $"{content.Length} characters with the hash {string.GetHashCode(content)}";
    }

    [TestMethod]
    public void TestDefaultError()
    {
        var handler = new EmptyReadHandler();
        Assert.Throws<XmlException>(() =>
            ((IXmlReadHandler)handler).OnError("error", 1, 1));
    }

    private static string NormalizeNewLines(string text)
    {
        return text.ReplaceLineEndings("\n").TrimEnd();
    }

    private static string ParseEvents(string xml, XmlParserOptions? options = null)
    {
        var handler = new XmlEventHandler { Writer = new StringWriter() };
        if (options.HasValue)
        {
            XmlParser.Parse(xml, ref handler, options.Value);
        }
        else
        {
            XmlParser.Parse(xml, ref handler);
        }

        return NormalizeNewLines(handler.Writer.ToString()!);
    }

    private static string ParseStreamEvents(string xml, XmlParserOptions options)
    {
        var handler = new XmlEventHandler { Writer = new StringWriter() };
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(xml));
        XmlParser.Parse(stream, ref handler, options);
        return NormalizeNewLines(handler.Writer.ToString()!);
    }

    private static string ParsePrint(string xml)
    {
        var handler = new XmlReadPrintHandler() { Writer = new StringWriter() };
        XmlParser.Parse(xml, ref handler);
        return NormalizeNewLines(handler.Writer.ToString()!);
    }

    private static string ParsePrint(Stream stream, XmlParserOptions options = default)
    {
        var handler = new XmlReadPrintHandler() { Writer = new StringWriter() };
        using (stream)
        {
            XmlParser.Parse(stream, ref handler, options);
        }

        return NormalizeNewLines(handler.Writer.ToString()!);
    }

    private static void CheckCharRange((int, int)[] ranges, Func<char, bool> check)
    {
        var builder = new StringBuilder();

        foreach (var range in ranges)
        {
            for (int i = range.Item1; i <= range.Item2; i++)
            {
                var rune = (char)(i);
                if (!check(rune))
                {
                    builder.AppendLine($"Error with {i:X} - Rune Category: {char.GetUnicodeCategory(rune)}");
                }
            }
        }

        var text = builder.ToString();
        Assert.AreEqual("", text);
    }

    /// <summary>
    /// Use a class to test this handler
    /// </summary>
    private class EmptyReadHandler : IXmlReadHandler
    {
        public TextWriter? Writer { get; set; }

        public void OnXmlDeclaration(ReadOnlySpan<char> version, ReadOnlySpan<char> encoding, ReadOnlySpan<char> standalone, int line, int column)
        {
            if (Writer is null) return;
            Writer.WriteLine($"XmlDeclaration({line + 1}:{column + 1}): version=\"{version}\" encoding=\"{encoding}\" standalone=\"{standalone}\"");
        }
    }

    private struct XmlEventHandler : IXmlReadHandler
    {
        public required TextWriter Writer { get; init; }

        public void OnXmlDeclaration(ReadOnlySpan<char> version, ReadOnlySpan<char> encoding, ReadOnlySpan<char> standalone, int line, int column)
            => Writer.WriteLine($"XmlDeclaration(version=\"{version}\", encoding=\"{encoding}\", standalone=\"{standalone}\")");

        public void OnBeginTag(ReadOnlySpan<char> name, int line, int column)
            => Writer.WriteLine($"BeginTag({name})");

        public void OnEndTagEmpty()
            => Writer.WriteLine("EndTagEmpty");

        public void OnEndTag(ReadOnlySpan<char> name, int line, int column)
            => Writer.WriteLine($"EndTag({name})");

        public void OnAttribute(ReadOnlySpan<char> name, ReadOnlySpan<char> value, int nameLine, int nameColumn, int valueLine, int valueColumn)
            => Writer.WriteLine($"Attribute({name}=\"{value}\")");

        public void OnText(ReadOnlySpan<char> text, int line, int column)
            => Writer.WriteLine($"Content({text})");

        public void OnError(string message, int line, int column)
            => Writer.WriteLine($"Error({message})");
    }

    private sealed class ProcessingInstructionHandler : IXmlReadHandler
    {
        public List<ProcessingInstruction> Instructions { get; } = [];

        public List<string> BeginTags { get; } = [];

        public int XmlDeclarationCount { get; private set; }

        public void OnXmlDeclaration(ReadOnlySpan<char> version, ReadOnlySpan<char> encoding, ReadOnlySpan<char> standalone, int line, int column)
            => XmlDeclarationCount++;

        public void OnProcessingInstruction(ReadOnlySpan<char> target, ReadOnlySpan<char> data, int line, int column)
            => Instructions.Add(new ProcessingInstruction(target.ToString(), data.ToString(), line, column));

        public void OnBeginTag(ReadOnlySpan<char> name, int line, int column)
            => BeginTags.Add(name.ToString());
    }

    private readonly record struct ProcessingInstruction(string Target, string Data, int Line, int Column);

    /// <summary>
    /// A stream that returns at most one byte per read, as a network stream or a pipe can.
    /// </summary>
    private sealed class OneByteReadStream(byte[] bytes) : MemoryStream(bytes)
    {
        public override int Read(byte[] buffer, int offset, int count) => base.Read(buffer, offset, Math.Min(count, 1));

        public override int Read(Span<byte> buffer) => base.Read(buffer.Slice(0, Math.Min(buffer.Length, 1)));
    }
}