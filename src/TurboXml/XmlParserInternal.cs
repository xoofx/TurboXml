// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System;
using System.Buffers;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Text;

namespace TurboXml;

/// <summary>
/// Internal class used to parse an XML document.
/// </summary>
/// <typeparam name="THandler">The handler to use to process the XML document.</typeparam>
/// <typeparam name="TCharProvider">The char provider to read the XML document.</typeparam>
internal ref struct XmlParserInternal
    <THandler, TCharProvider>
    where THandler : IXmlReadHandler
    where TCharProvider : ICharProvider
{
    private int _line;
    private int _column;
    private ref THandler _handler;
    private ref TCharProvider _stream;
    private int _contentLine;
    private int _contentColumn;
    private bool _xmlParsingBody;
    private bool _isInProlog;
    private bool _hasDocumentTypeDeclaration;
    private readonly bool _ignoreDtd;
    private readonly bool _rejectFragments;
    private bool _hasRootElement;

    private char[] _buffer;
    private int _length;
    private int _lastNameStackIndex;

    // For a string input, the content in progress when it is long and the same as in the input: the input from _sliceStart
    // to _sliceEnd, then the buffer from _sliceBufferStart (see StartOrExtendSlice). Else _sliceEnd is NoSlice or ContentChanged.
    private int _sliceStart;
    private int _sliceEnd;
    private int _sliceBufferStart;

    private const int NoSlice = -1;
    private const int ContentChanged = -2;

    /// <summary>
    /// The length from which a content of a string input can be a slice of the input instead of a copy in the buffer.
    /// </summary>
    internal const int MinSliceLength = 8 * 1024;

    public XmlParserInternal(ref THandler handler, ref TCharProvider stream, XmlParserOptions options)
    {
        _handler = ref handler;
        _stream = ref stream;
        _buffer = ArrayPool<char>.Shared.Rent(128);
        _sliceEnd = NoSlice;
        _column = -1;
        _isInProlog = true;
        _ignoreDtd = options.IgnoreDtd;
        _rejectFragments = options.RejectFragments;
    }

    public void Dispose()
    {
        if (_buffer != null)
        {
            ArrayPool<char>.Shared.Return(_buffer);
            _buffer = null!;
        }
    }

    public void Parse()
    {
        try
        {
            ParseImpl();
        }
        catch (XmlThrowHelper.InternalXmlException e)
        {
            _handler.OnError(e.Message, e.Line, e.Column);
        }
    }

    private void ParseImpl()
    {
        while (true)
        {
            if (Vector128.IsHardwareAccelerated)
            {
                // Process the content of the attribute using SIMDc
                while (_stream.TryPreviewChar128(out var data))
                {
                    // If there is a surrogate character, we need to stop the parsing
                    var test = Vector128.LessThan(data, Vector128.Create((ushort)' '));
                    test |= Vector128.GreaterThanOrEqual(data, Vector128.Create((ushort)XmlChar.HIGH_SURROGATE_START));
                    test |= Vector128.Equals(data, Vector128.Create((ushort)'&'));
                    test |= Vector128.Equals(data, Vector128.Create((ushort)'<'));
                    test |= Vector128.Equals(data, Vector128.Create((ushort)']'));
                    if (test != Vector128<ushort>.Zero)
                    {
                        break;
                    }

                    AppendContent(data);
                    _stream.Advance(Vector128<ushort>.Count);
                    _column += Vector128<ushort>.Count;

                    // Track the prolog as the scalar path does. The block has no control character,
                    // so it is whitespace only when all its characters are spaces.
                    _xmlParsingBody = true;
                    if (data != Vector128.Create((ushort)' '))
                    {
                        _isInProlog = false;
                    }
                }
            }

            char c = default;
            if (!TryReadNext(ref c))
            {
                break;
            }

        ProcessNextChar:
            switch (c)
            {
                case '<':
                    FlushCharacterBuffer();
                    c = ReadNext();

                    if (c == '?')
                    {
                        ParseXmlDeclarationOrProcessingInstruction();
                    }
                    else if (c == '!')
                    {
                        c = ReadNext();
                        if (c == '-')
                        {
                            ParseComment();
                        }
                        else if (c == '[')
                        {
                            // Report the section at its '<', two characters before the '['
                            if (_rejectFragments && !HasElementsInStack)
                                XmlThrowHelper.ThrowInvalidXml(XmlThrow.InvalidTextOutsideRootElement, _line, _column - 2);

                            _isInProlog = false;
                            ParseCData();
                        }
                        else if (c == 'D' && _ignoreDtd)
                        {
                            ParseDocumentTypeDeclaration();
                        }
                        else
                            ParseUnsupportedXmlDirective();
                    }
                    else if (c == '/')
                    {
                        _isInProlog = false;
                        ParseEndTag();
                    }
                    else
                    {
                        _isInProlog = false;
                        ParseBeginTag(c);
                    }

                    _xmlParsingBody = true;

                    _contentLine = _line;
                    _contentColumn = _column + 1;

                    break;
                case '&':
                    // [27] Misc ::= Comment | PI | S, so a reference is not allowed outside the root element
                    if (_rejectFragments && !HasElementsInStack)
                        ThrowReferenceOutsideRootElement();

                    _xmlParsingBody = true;
                    _isInProlog = false;
                    ParseEntity(ref c);
                    break;

                case ']':
                    // [14] CharData ::= [^<&]* - ([^<&]* ']]>' [^<&]*)
                    _xmlParsingBody = true;
                    _isInProlog = false;
                    AppendContent(c);

                    if (!TryReadNext(ref c))
                    {
                        goto EndOfStream;
                    }

                    if (c != ']')
                    {
                        goto ProcessNextChar;
                    }

                    do
                    {
                        AppendContent(c);
                        if (!TryReadNext(ref c))
                        {
                            goto EndOfStream;
                        }
                    } while (c == ']');

                    if (c == '>')
                    {
                        XmlThrowHelper.ThrowInvalidXml(XmlThrow.InvalidCDATAEndInText, _line, _column - 2);
                    }

                    goto ProcessNextChar;

                case '\n':
                    _xmlParsingBody = true;
                    _line++;
                    _column = -1;
                    AppendContent(c);
                    break;

                case '\r':
                    _xmlParsingBody = true;
                    // As per the XML spec, we need to normalize \r and \r\n to \n
                    MarkContentChanged();
                    AppendContent('\n');
                    _line++;
                    _column = -1;

                    if (!TryReadNext(ref c))
                    {
                        goto EndOfStream;
                    }

                    if (c == '\n')
                    {
                        _column = -1;
                    }
                    else
                    {
                        goto ProcessNextChar;
                    }

                    break;

                default:
                    _xmlParsingBody = true;
                    if (!XmlChar.IsWhiteSpace(c))
                    {
                        _isInProlog = false;
                    }

                    if (XmlChar.IsChar(c))
                    {
                        AppendContent(c);
                    }
                    else
                    {
                        if (char.IsHighSurrogate(c))
                        {
                            AppendContent(c);
                            AppendContent(ReadLowSurrogate());
                        }
                        else
                        {
                            ThrowInvalidXml(XmlThrow.InvalidCharacterFound);
                        }
                    }
                    break;

            }
        }

    EndOfStream:
        FlushCharacterBuffer();

        // Flush any errors of opened tags
        if (HasElementsInStack)
        {
            CheckLastClosingElements();
        }
        else if (_rejectFragments && !_hasRootElement)
        {
            // [1] document ::= prolog element Misc*
            ThrowInvalidXml(XmlThrow.InvalidMissingRootElement);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void CheckLastClosingElements()
    {
        while (HasElementsInStack)
        {
            var name = PopTagName();
            _handler.OnError($"Invalid tag {name} not closed at the end of the document.", _line, _column);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private ReadOnlySpan<char> GetTextSpan() => GetTextSpan(_lastNameStackIndex);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private ReadOnlySpan<char> GetTextSpan(int index)
    {
        return _buffer.AsSpan(index, _length - index);
    }

    private void ParseBeginTag(char c)
    {
        // Start-tag
        // [40]    STag    ::=    '<' Name (S Attribute)* S? '>' [WFC: Unique Att Spec]

        int line = _line;
        int column = _column;
        int startNameIndex = _length;
        if (!TryParseName(ref c))
            XmlThrowHelper.ThrowInvalidXml(XmlThrow.InvalidBeginTag, line, column);

        if (_rejectFragments && !HasElementsInStack)
        {
            if (_hasRootElement)
                XmlThrowHelper.ThrowInvalidXml(XmlThrow.InvalidSecondRootElement, line, column);

            _hasRootElement = true;
        }

        // Appending the length can grow the buffer and return the previous one to the pool: take the name afterwards
        var nameLength = _length - startNameIndex;
        AppendInt(nameLength);
        _lastNameStackIndex = _length;

        _handler.OnBeginTag(_buffer.AsSpan(startNameIndex, nameLength), line, column);

        while (true)
        {
            var hasSpaces = SkipSpaces(ref c);

            switch (c)
            {
                case '>':
                    return;
                case '/':
                    c = ReadNext();

                    if (c != '>')
                        ThrowInvalidXml(XmlThrow.InvalidEndTagEmpty);

                    _handler.OnEndTagEmpty();

                    // We pop the tag name as it is an empty tag
                    // No need to check if the stack is empty as we are in a start tag
                    PopTagName();

                    return;
                default:
                    if (!hasSpaces)
                        ThrowInvalidXml(XmlThrow.InvalidCharacterExpectingWhiteSpace);

                    ParseAttribute(c);
                    break;
            }

            c = ReadNext();
        }
    }

    private bool TryParseName(ref char c)
    {
        if (XmlChar.IsNameStartChar(c))
        {
            AppendCharacter(c);
        }
        else if (XmlChar.IsNameHighSurrogate(c))
        {
            AppendCharacter(c);
            AppendCharacter(ReadLowSurrogate());
        }
        else
        {
            return false;
        }

        // Try batch to read a name
        if (Vector128.IsHardwareAccelerated)
        {
            // Process the content of the attribute using SIMD
            while (_stream.TryPreviewChar128(out var data))
            {
                if (XmlChar.IsCommonNameChar(data))
                {
                    AppendCharacters(data);
                    _stream.Advance(Vector128<ushort>.Count);
                    _column += Vector128<ushort>.Count;
                }
                else
                {
                    break;
                }
            }
        }

        while (TryReadNext(ref c))
        {
            if (XmlChar.IsNameChar(c))
            {
                AppendCharacter(c);
            }
            else if (XmlChar.IsNameHighSurrogate(c))
            {
                AppendCharacter(c);
                AppendCharacter(ReadLowSurrogate());
            }
            else
            {
                break;
            }
        }

        return true;
    }

    [SkipLocalsInit]
    private void ParseAttribute(char c)
    {
        // [41]    Attribute    ::=    Name Eq AttValue
        int nameLine = _line;
        int nameColumn = _column;
        if (!TryParseName(ref c))
            ThrowInvalidXml(XmlThrow.InvalidAttributeName);

        // We don't clear the buffer after parsing the attribute name as we are going to use it for the attribute value
        var nameLength = _length - _lastNameStackIndex;

        SkipSpaces(ref c);
        if (c != '=')
            ThrowInvalidXml(XmlThrow.InvalidCharacterExpectingEqual);

        c = ReadNext();
        SkipSpaces(ref c);

        int valueLine = _line;
        int valueColumn = _column;
        var attributeValue = ParseAttributeValue(c);

        // Take the name after the value: a long value can grow the buffer and return the previous one to the pool
        var attributeName = new ReadOnlySpan<char>(_buffer, _lastNameStackIndex, nameLength);
        _handler.OnAttribute(attributeName, attributeValue, nameLine, nameColumn, valueLine, valueColumn);
        ClearCharacterBuffer();
    }


    private ReadOnlySpan<char> ParseAttributeValue(char c)
    {
        // [10] AttValue   ::=   '"' ([^<&"] | Reference)* '"'
        //                    |  "'" ([^<&'] | Reference)* "'"

        if (c != '"' && c != '\'')
            ThrowInvalidXml(XmlThrow.InvalidAttributeValueExpectingQuoteOrDoubleQuote);

        var startChar = c;
        int startIndex = _length;

        if (Vector256.IsHardwareAccelerated)
        {
            // Process the content of the attribute using SIMD
            while (_stream.TryPreviewChar256(out var data))
            {
                // If there is a surrogate character, we need to stop the parsing
                var test = Vector256.Equals(data, Vector256.Create((ushort)startChar));
                test |= Vector256.GreaterThanOrEqual(data, Vector256.Create((ushort)XmlChar.HIGH_SURROGATE_START));
                test |= Vector256.Equals(data, Vector256.Create((ushort)'&'));
                test |= Vector256.LessThan(data, Vector256.Create((ushort)' '));
                test |= Vector256.Equals(data, Vector256.Create((ushort)'<'));
                if (test != Vector256<ushort>.Zero)
                {
                    break;
                }

                AppendContent(data, startIndex);

                _stream.Advance(Vector256<ushort>.Count);
                _column += Vector256<ushort>.Count;
            }
        }
        else if (Vector128.IsHardwareAccelerated)
        {
            // Process the content of the attribute using SIMD
            while (_stream.TryPreviewChar128(out var data))
            {
                // If there is a surrogate character, we need to stop the parsing
                var test = Vector128.Equals(data, Vector128.Create((ushort)startChar));
                test |= Vector128.GreaterThanOrEqual(data, Vector128.Create((ushort)XmlChar.HIGH_SURROGATE_START));
                test |= Vector128.Equals(data, Vector128.Create((ushort)'&'));
                test |= Vector128.LessThan(data, Vector128.Create((ushort)' '));
                test |= Vector128.Equals(data, Vector128.Create((ushort)'<'));
                if (test != Vector128<ushort>.Zero)
                {
                    break;
                }

                AppendContent(data, startIndex);

                _stream.Advance(Vector128<ushort>.Count);
                _column += Vector128<ushort>.Count;
            }
        }

        while (true)
        {
            c = ReadNext();

        ProcessNextChar:

            switch (c)
            {
                case '<':
                    ThrowInvalidXml(XmlThrow.InvalidCharacterLessThanInAttributeValue);
                    break;
                case '&':
                    // A character reference keeps its character, such as &#xD; or &#x9;
                    ParseEntity(ref c);
                    continue;

                // As per the XML spec, \r\n and \r are normalized to \n (2.11),
                // then each literal whitespace character of an attribute value is passed as a space (3.3.3)
                case '\t':
                    MarkContentChanged();
                    AppendContent(' ', startIndex);
                    break;
                case '\n':
                    _line++;
                    _column = -1;

                    MarkContentChanged();
                    AppendContent(' ', startIndex);
                    break;
                case '\r':
                    MarkContentChanged();
                    AppendContent(' ', startIndex);

                    _line++;
                    _column = -1;
                    c = ReadNext();

                    if (c != '\n')
                    {
                        goto ProcessNextChar;
                    }
                    else
                    {
                        _column = -1;
                    }

                    break;
                default:
                    if (c == startChar)
                    {
                        return GetContentSpan(startIndex);
                    }

                    AppendContent(c, startIndex);

                    if (!XmlChar.IsAttrValueChar(c))
                    {
                        if (char.IsHighSurrogate(c))
                        {
                            AppendContent(ReadLowSurrogate(), startIndex);
                        }
                        else
                        {
                            ThrowInvalidXml(XmlThrow.InvalidCharacterInAttributeValue);
                        }
                    }
                    break;
            }
        }
    }

    private const int MaxCodePoint = 0x10FFFF;

    private void ParseEntity(ref char c)
    {
        // The content gets the character of the reference, not the reference. It is then in the buffer only.
        MarkContentChanged();

        // Parse EntityName
        c = ReadNext();
        int line = _line;
        int column = _column;

        if (c == '#')
        {
            c = ReadNext();

            int charCodePoint;
            if (c == 'x')
            {
                c = ReadNext();

                if (!XmlChar.TryGetHexDigit(c, out charCodePoint))
                    ThrowInvalidXml(XmlThrow.InvalidHexDigit);

                while (TryReadNext(ref c))
                {
                    if (XmlChar.TryGetHexDigit(c, out int newValue))
                    {
                        charCodePoint = (charCodePoint << 4) + newValue;
                        if (charCodePoint > MaxCodePoint)
                            XmlThrowHelper.ThrowInvalidXml(XmlThrow.InvalidCharacterFound, line, column);
                    }
                    else
                    {
                        break;
                    }
                }
            }
            else
            {
                charCodePoint = c - '0';
                if ((uint)charCodePoint > 9)
                    ThrowInvalidXml(XmlThrow.InvalidDigit);

                while (TryReadNext(ref c))
                {
                    var d = c - '0';
                    if ((uint)d <= 9)
                    {
                        charCodePoint = charCodePoint * 10 + d;
                        if (charCodePoint > MaxCodePoint)
                            XmlThrowHelper.ThrowInvalidXml(XmlThrow.InvalidCharacterFound, line, column);
                    }
                    else
                    {
                        break;
                    }
                }
            }

            if (!Rune.TryCreate(charCodePoint, out var rune))
                XmlThrowHelper.ThrowInvalidXml(XmlThrow.InvalidCharacterFound, line, column);

            AppendValidRune(rune);

            if (c != ';')
                ThrowInvalidXml(XmlThrow.InvalidCharacterFoundExpectingSemiComma);

            // [WFC: Legal Character] Characters referred to using character references MUST match the production for Char.
            if (charCodePoint <= char.MaxValue && !XmlChar.IsChar((char)charCodePoint))
                XmlThrowHelper.ThrowInvalidXml(XmlThrow.InvalidCharacterFound, line, column);
            return;
        }


        var rc = (char)0;

        switch (c)
        {
            case 'l':
                if (TryReadNext(ref c) && c == 't')
                {
                    rc = '<';
                }

                break;
            case 'g':
                if (TryReadNext(ref c) && c == 't')
                {
                    rc = '>';
                }

                break;
            case 'a':
                if (TryReadNext(ref c))
                {
                    if (c == 'm' && TryReadNext(ref c) && c == 'p')
                    {
                        rc = '&';
                    }
                    else if (c == 'p' && TryReadNext(ref c) && c == 'o' && TryReadNext(ref c) && c == 's')
                    {
                        rc = '\'';
                    }
                }

                break;
            case 'q':
                if (TryReadNext(ref c) & c == 'u' && TryReadNext(ref c) && c == 'o' && TryReadNext(ref c) && c == 't')
                {
                    rc = '"';
                }

                break;
        }

        if (rc == 0)
            XmlThrowHelper.ThrowInvalidXml(XmlThrow.InvalidEntityName, line, column);

        c = ReadNext();
        if (c != ';')
            ThrowInvalidXml(XmlThrow.InvalidCharacterFoundExpectingSemiComma);

        AppendCharacter(rc);
    }

    private void ExpectSpaces(ref char c)
    {
        if (!XmlChar.IsWhiteSpace(c))
            ThrowInvalidXml(XmlThrow.InvalidCharacterFoundExpectingWhitespace);

        SkipSpaces(ref c);
    }

    private bool SkipSpaces(ref char c)
    {
        bool hasSpaces = false;
        while (true)
        {
        NextCharacter:
            switch (c)
            {
                case ' ':
                case '\t':
                    hasSpaces = true;
                    break;
                case '\n':
                    _line++;
                    _column = -1;
                    hasSpaces = true;
                    break;
                case '\r':
                    _line++;
                    _column = -1;
                    c = ReadNext();
                    hasSpaces = true;

                    if (c != '\n')
                    {
                        goto NextCharacter;
                    }
                    else
                    {
                        _column = -1;
                    }

                    break;
                default:
                    return hasSpaces;
            }

            c = ReadNext();
        }
    }

    private void ParseEndTag()
    {
        // Skip /
        var column = _column + 1;
        var line = _line;

        if (!HasElementsInStack)
            XmlThrowHelper.ThrowInvalidXml(XmlThrow.InvalidEndTagNameFoundNotMatchingBeginTag, line, column);

        var name = PopTagName();

        var remaining = name;

        // We check for Vector128 but we process with Vector256, as it can translate to use Vector128 behind the scene
        if (Vector128.IsHardwareAccelerated)
        {
            while (remaining.Length >= Vector256<ushort>.Count && _stream.TryPreviewChar256(out var data))
            {
                if (data != Vector256.Create(MemoryMarshal.Cast<char, ushort>(remaining)))
                    XmlThrowHelper.ThrowInvalidXml(XmlThrow.InvalidEndTagName, line, column);

                _stream.Advance(Vector256<ushort>.Count);
                // A surrogate pair counts as one column
                var lowSurrogates = Vector256.Equals(data & Vector256.Create((ushort)0xFC00), Vector256.Create((ushort)0xDC00));
                _column += Vector256<ushort>.Count - BitOperations.PopCount(lowSurrogates.ExtractMostSignificantBits());
                remaining = remaining.Slice(Vector256<ushort>.Count);
            }
        }

        char c;
        foreach (var expected in remaining)
        {
            c = ReadNext();
            if (c != expected)
                XmlThrowHelper.ThrowInvalidXml(XmlThrow.InvalidEndTagName, line, column);

            // A surrogate pair counts as one column
            if (char.IsLowSurrogate(c))
                _column--;
        }

        c = ReadNext();

        SkipSpaces(ref c);

        if (c != '>')
            ThrowInvalidXml(XmlThrow.InvalidCharacterFoundExpectingClosingLessThan);

        _handler.OnEndTag(name, line, column);
    }

    private void ParseUnsupportedXmlDirective()
        => ThrowInvalidXml(XmlThrow.UnsupportedXmlDirective);

    private void ParseDocumentTypeDeclaration()
    {
        if (!_isInProlog || _hasDocumentTypeDeclaration)
            ThrowInvalidXml(XmlThrow.InvalidDocumentTypeDeclaration);

        _hasDocumentTypeDeclaration = true;

        var c = 'D';
        foreach (var expected in "OCTYPE")
        {
            c = ReadNext();
            if (c != expected)
                ThrowInvalidXml(XmlThrow.InvalidDocumentTypeDeclaration);
        }

        c = ReadNext();
        ExpectSpaces(ref c);
        if (!TryParseName(ref c))
            ThrowInvalidXml(XmlThrow.InvalidDocumentTypeDeclaration);

        ClearCharacterBuffer();
        SkipSpaces(ref c);

        if (c == '>')
            return;

        if (c == '[')
        {
            ParseDtdInternalSubset();
            return;
        }

        ParseDtdExternalId(ref c);
        SkipSpaces(ref c);

        if (c == '>')
            return;

        if (c == '[')
        {
            ParseDtdInternalSubset();
            return;
        }

        ThrowInvalidXml(XmlThrow.InvalidDocumentTypeDeclaration);
    }

    private void ParseDtdExternalId(ref char c)
    {
        if (c == 'S')
        {
            ExpectDtdKeyword("SYSTEM", ref c);
            ExpectSpaces(ref c);
            ParseDtdLiteral(ref c, false);
            return;
        }

        if (c == 'P')
        {
            ExpectDtdKeyword("PUBLIC", ref c);
            ExpectSpaces(ref c);
            ParseDtdLiteral(ref c, true);
            ExpectSpaces(ref c);
            ParseDtdLiteral(ref c, false);
            return;
        }

        ThrowInvalidXml(XmlThrow.InvalidDocumentTypeDeclaration);
    }

    private void ExpectDtdKeyword(string keyword, ref char c)
    {
        foreach (var expected in keyword)
        {
            if (c != expected)
                ThrowInvalidXml(XmlThrow.InvalidDocumentTypeDeclaration);

            c = ReadNext();
        }
    }

    private void ParseDtdLiteral(ref char c, bool isPublicIdentifier)
    {
        if (c != '"' && c != '\'')
            ThrowInvalidXml(XmlThrow.InvalidDocumentTypeDeclaration);

        var delimiter = c;
        while (true)
        {
            c = ReadNext();

        ProcessCharacter:
            if (c == delimiter)
            {
                c = ReadNext();
                return;
            }

            switch (c)
            {
                case '\n':
                    _line++;
                    _column = -1;
                    break;
                case '\r':
                    _line++;
                    _column = -1;
                    c = ReadNext();
                    if (c == '\n')
                    {
                        _column = -1;
                    }
                    else
                    {
                        goto ProcessCharacter;
                    }

                    break;
                default:
                    if (XmlChar.IsChar(c) && (!isPublicIdentifier || IsPublicIdentifierChar(c)))
                    {
                        break;
                    }

                    if (char.IsHighSurrogate(c))
                    {
                        ReadLowSurrogate();
                        break;
                    }

                    ThrowInvalidXml(XmlThrow.InvalidDocumentTypeDeclaration);
                    break;
            }
        }
    }

    private void ParseDtdInternalSubset()
    {
        var c = ReadNext();
        while (true)
        {
        ProcessCharacter:
            switch (c)
            {
                case ']':
                    c = ReadNext();
                    SkipSpaces(ref c);
                    if (c != '>')
                        ThrowInvalidXml(XmlThrow.InvalidDocumentTypeDeclaration);

                    return;
                case '\'':
                case '"':
                    ParseDtdLiteral(ref c, false);
                    goto ProcessCharacter;
                case '<':
                    c = ReadNext();
                    if (c == '!')
                    {
                        c = ReadNext();
                        if (c == '-')
                        {
                            ParseDtdComment();
                        }
                        else
                        {
                            ParseDtdMarkupDeclaration(ref c);
                        }
                    }
                    else if (c == '?')
                    {
                        ParseDtdProcessingInstruction();
                    }
                    else
                    {
                        ThrowInvalidXml(XmlThrow.InvalidDocumentTypeDeclaration);
                    }

                    break;
                case '\n':
                    _line++;
                    _column = -1;
                    break;
                case '\r':
                    _line++;
                    _column = -1;
                    c = ReadNext();
                    if (c == '\n')
                    {
                        _column = -1;
                    }
                    else
                    {
                        goto ProcessCharacter;
                    }

                    break;
                default:
                    if (XmlChar.IsChar(c))
                    {
                        break;
                    }

                    if (char.IsHighSurrogate(c))
                    {
                        ReadLowSurrogate();
                        break;
                    }

                    ThrowInvalidXml(XmlThrow.InvalidDocumentTypeDeclaration);
                    break;
            }

            c = ReadNext();
        }
    }

    private void ParseDtdMarkupDeclaration(ref char c)
    {
        while (true)
        {
        ProcessCharacter:
            switch (c)
            {
                case '>':
                    return;
                case '\'':
                case '"':
                    ParseDtdLiteral(ref c, false);
                    goto ProcessCharacter;
                case '\n':
                    _line++;
                    _column = -1;
                    break;
                case '\r':
                    _line++;
                    _column = -1;
                    c = ReadNext();
                    if (c == '\n')
                    {
                        _column = -1;
                    }
                    else
                    {
                        goto ProcessCharacter;
                    }

                    break;
                default:
                    if (XmlChar.IsChar(c))
                    {
                        break;
                    }

                    if (char.IsHighSurrogate(c))
                    {
                        ReadLowSurrogate();
                        break;
                    }

                    ThrowInvalidXml(XmlThrow.InvalidDocumentTypeDeclaration);
                    break;
            }

            c = ReadNext();
        }
    }

    private void ParseDtdComment()
    {
        if (ReadNext() != '-')
            ThrowInvalidXml(XmlThrow.InvalidDocumentTypeDeclaration);

        while (true)
        {
            var c = ReadNext();

        ProcessCharacter:
            switch (c)
            {
                case '-':
                    c = ReadNext();
                    if (c == '-')
                    {
                        if (ReadNext() != '>')
                            ThrowInvalidXml(XmlThrow.InvalidDocumentTypeDeclaration);

                        return;
                    }

                    goto ProcessCharacter;
                case '\n':
                    _line++;
                    _column = -1;
                    break;
                case '\r':
                    _line++;
                    _column = -1;
                    c = ReadNext();
                    if (c == '\n')
                    {
                        _column = -1;
                    }
                    else
                    {
                        goto ProcessCharacter;
                    }

                    break;
                default:
                    if (XmlChar.IsCommentChar(c))
                    {
                        break;
                    }

                    if (char.IsHighSurrogate(c))
                    {
                        ReadLowSurrogate();
                        break;
                    }

                    ThrowInvalidXml(XmlThrow.InvalidDocumentTypeDeclaration);
                    break;
            }
        }
    }

    private void ParseDtdProcessingInstruction()
    {
        var c = ReadNext();
        if (!TryParseName(ref c))
            ThrowInvalidXml(XmlThrow.InvalidDocumentTypeDeclaration);

        var target = GetTextSpan();
        if (target.Length == 3
            && (target[0] == 'x' || target[0] == 'X')
            && (target[1] == 'm' || target[1] == 'M')
            && (target[2] == 'l' || target[2] == 'L'))
        {
            ThrowInvalidXml(XmlThrow.InvalidDocumentTypeDeclaration);
        }

        ClearCharacterBuffer();
        ParseProcessingInstruction(0, 0, 0, 0, ref c, false);
    }

    private static bool IsPublicIdentifierChar(char c)
    {
        return char.IsAsciiLetterOrDigit(c)
            || c is ' ' or '\r' or '\n' or '-' or '\'' or '(' or ')' or '+' or ',' or '.' or '/' or ':' or '=' or '?' or ';' or '!' or '*' or '#' or '@' or '$' or '_' or '%';
    }

    private void ParseCData()
    {
        char c;
        foreach (var check in "CDATA[")
        {
            c = ReadNext();
            if (c != check)
                ThrowInvalidXml(XmlThrow.InvalidCDATAStart);
        }

        int startLine = _line;
        int startColumn = _column + 1;

        while (true)
        {
            if (Vector128.IsHardwareAccelerated)
            {
                // Process the content of the attribute using SIMD
                while (_stream.TryPreviewChar128(out var data))
                {
                    var test = Vector128.Equals(data, Vector128.Create((ushort)']'));
                    test |= Vector128.GreaterThanOrEqual(data, Vector128.Create((ushort)XmlChar.HIGH_SURROGATE_START));
                    test |= Vector128.LessThan(data, Vector128.Create((ushort)' '));
                    if (test != Vector128<ushort>.Zero)
                    {
                        break;
                    }

                    AppendContent(data);
                    _stream.Advance(Vector128<ushort>.Count);
                    _column += Vector128<ushort>.Count;
                }
            }

            c = ReadNext();

        ProcessNextChar:
            switch (c)
            {
                case ']':
                    c = ReadNext();

                    if (c == ']')
                    {
                        c = ReadNext();

                        // [21] CDEnd ::= ']]>' ends the section at the first ]]>, so each extra ] before it is content
                        while (c == ']')
                        {
                            AppendContent(']');
                            c = ReadNext();
                        }

                        if (c == '>')
                        {
                            _handler.OnCData(GetContentSpan(_lastNameStackIndex), startLine, startColumn);
                            ClearCharacterBuffer();
                            return;
                        }

                        AppendContent(']');
                    }

                    AppendContent(']');
                    goto ProcessNextChar;

                case '\n':
                    _line++;
                    _column = -1;
                    AppendContent(c);
                    break;
                case '\r':
                    // As per the XML spec, we need to normalize \r and \r\n to \n
                    MarkContentChanged();
                    AppendContent('\n');
                    _line++;
                    _column = -1;
                    c = ReadNext();

                    if (c == '\n')
                    {
                        _column = -1;
                    }
                    else
                    {
                        goto ProcessNextChar;
                    }

                    break;
                default:
                    if (XmlChar.IsCDATAChar(c))
                    {
                        AppendContent(c);
                    }
                    else
                    {
                        if (char.IsHighSurrogate(c))
                        {
                            AppendContent(c);
                            AppendContent(ReadLowSurrogate());
                        }
                        else
                        {
                            ThrowInvalidXml(XmlThrow.InvalidCharacterFound);
                        }
                    }
                    break;
            }
        }
    }

    private void ParseComment()
    {
        var c = ReadNext();
        if (c != '-')
            ThrowInvalidXml(XmlThrow.InvalidCommentStart);

        int startLine = _line;
        int startColumn = _column + 1;

        while (true)
        {
            if (Vector128.IsHardwareAccelerated)
            {
                // Process the content of the attribute using SIMD
                while (_stream.TryPreviewChar128(out var data))
                {
                    var test = Vector128.Equals(data, Vector128.Create((ushort)'-'));
                    test |= Vector128.GreaterThanOrEqual(data, Vector128.Create((ushort)XmlChar.HIGH_SURROGATE_START));
                    test |= Vector128.LessThan(data, Vector128.Create((ushort)' '));
                    if (test != Vector128<ushort>.Zero)
                    {
                        break;
                    }

                    AppendContent(data);
                    _stream.Advance(Vector128<ushort>.Count);
                    _column += Vector128<ushort>.Count;
                }
            }

            c = ReadNext();

        ProcessNextChar:
            switch (c)
            {
                case '-':
                    c = ReadNext();

                    if (c == '-')
                    {
                        c = ReadNext();
                        if (c != '>')
                            ThrowInvalidXml(XmlThrow.InvalidDoubleDashFoundExpectingClosingLessThan);

                        var span = GetContentSpan(_lastNameStackIndex);
                        _handler.OnComment(span, startLine, startColumn);
                        ClearCharacterBuffer();
                        return;
                    }

                    AppendContent('-');
                    goto ProcessNextChar;

                case '\n':
                    _line++;
                    _column = -1;
                    AppendContent(c);
                    break;

                case '\r':
                    // As per the XML spec, we need to normalize \r and \r\n to \n
                    MarkContentChanged();
                    AppendContent('\n');
                    _line++;
                    _column = -1;
                    c = ReadNext();

                    if (c == '\n')
                    {
                        _column = -1;
                    }
                    else
                    {
                        goto ProcessNextChar;
                    }

                    break;

                default:
                    if (XmlChar.IsCommentChar(c))
                    {
                        AppendContent(c);
                    }
                    else
                    {
                        if (char.IsHighSurrogate(c))
                        {
                            AppendContent(c);
                            AppendContent(ReadLowSurrogate());
                        }
                        else
                        {
                            ThrowInvalidXml(XmlThrow.InvalidCharacterFound);
                        }
                    }
                    break;
            }
        }
    }

    private void ParseXmlDeclarationOrProcessingInstruction()
    {
        var startLine = _line;
        var startColumn = _column;

        char c = ReadNext();

        var targetStart = _length;
        if (!TryParseName(ref c))
            ThrowInvalidXml(XmlThrow.InvalidProcessingInstructionExpectingXml);

        var targetLength = _length - targetStart;
        var target = GetTextSpan(targetStart).Slice(0, targetLength);
        if (target.SequenceEqual("xml".AsSpan()))
        {
            if (_xmlParsingBody)
                XmlThrowHelper.ThrowInvalidXml(XmlThrow.InvalidXMLDeclarationMustBeFirst, startLine, startColumn);

            ClearCharacterBuffer();
            ParseXmlDeclaration(startLine, startColumn, ref c);
            return;
        }

        if (target.Length == 3
            && (target[0] == 'x' || target[0] == 'X')
            && (target[1] == 'm' || target[1] == 'M')
            && (target[2] == 'l' || target[2] == 'L'))
        {
            ThrowInvalidXml(XmlThrow.InvalidProcessingInstructionExpectingXml);
        }

        ParseProcessingInstruction(targetStart, targetLength, startLine, startColumn, ref c);
    }

    private void ParseProcessingInstruction(int targetStart, int targetLength, int startLine, int startColumn, ref char c, bool reportInstruction = true)
    {
        var dataStart = _length;
        var hasDataSeparator = XmlChar.IsWhiteSpace(c);
        if (c == '?')
        {
            c = ReadNext();
            if (c == '>')
            {
                if (reportInstruction)
                {
                    _handler.OnProcessingInstruction(GetTextSpan(targetStart).Slice(0, targetLength), ReadOnlySpan<char>.Empty, startLine, startColumn);
                }

                ClearCharacterBuffer();
                return;
            }

            if (reportInstruction)
                AppendCharacter('?');
        }

        while (true)
        {
        ProcessNextChar:
            switch (c)
            {
                case '?':
                    c = ReadNext();
                    if (c == '>')
                    {
                        if (!hasDataSeparator)
                            ThrowInvalidXml(XmlThrow.InvalidProcessingInstructionExpectingWhitespaceOrQuestionGreaterThan);

                        if (reportInstruction)
                        {
                            _handler.OnProcessingInstruction(GetTextSpan(targetStart).Slice(0, targetLength), GetTextSpan(dataStart), startLine, startColumn);
                        }

                        ClearCharacterBuffer();
                        return;
                    }

                    if (reportInstruction)
                        AppendCharacter('?');

                    goto ProcessNextChar;
                case '\n':
                    _line++;
                    _column = -1;
                    if (reportInstruction)
                        AppendCharacter(c);

                    break;
                case '\r':
                    _line++;
                    _column = -1;
                    if (!TryReadNext(ref c))
                        ThrowInvalidXml(XmlThrow.InvalidEndOfXMLStream);

                    if (c == '\n')
                    {
                        _column = -1;
                        if (reportInstruction)
                        {
                            AppendCharacter('\r');
                            AppendCharacter(c);
                        }
                    }
                    else
                    {
                        if (reportInstruction)
                            AppendCharacter('\r');

                        goto ProcessNextChar;
                    }

                    break;
                default:
                    if (XmlChar.IsChar(c))
                    {
                        if (reportInstruction)
                            AppendCharacter(c);

                        break;
                    }

                    if (char.IsHighSurrogate(c))
                    {
                        var lowSurrogate = ReadLowSurrogate();
                        if (reportInstruction)
                        {
                            AppendCharacter(c);
                            AppendCharacter(lowSurrogate);
                        }

                        break;
                    }

                    ThrowInvalidXml(XmlThrow.InvalidCharacterFound);
                    break;
            }

            c = ReadNext();
        }
    }

    private void ParseXmlDeclaration(int startLine, int startColumn, ref char c)
    {
        // Prolog
        // [22]    prolog    ::=    XMLDecl? Misc* (doctypedecl Misc*)?
        // [23]    XMLDecl    ::=    '<?xml' VersionInfo EncodingDecl? SDDecl? S? '?>'
        // [24]    VersionInfo    ::=    S 'version' Eq ("'" VersionNum "'" | '"' VersionNum '"')
        // [25]    Eq    ::=    S? '=' S?
        // [26]    VersionNum    ::=    '1.' [0-9]+
        // [27]    Misc    ::=    Comment | PI | S

        ExpectSpaces(ref c);

        var line = _line;
        var column = _column;
        // Parse version
        if (!TryParseName(ref c) || !GetTextSpan().SequenceEqual("version".AsSpan()))
            XmlThrowHelper.ThrowInvalidXml(XmlThrow.InvalidProcessingInstructionExpectingVersionAttribute, line, column);

        ClearCharacterBuffer();

        SkipSpaces(ref c);
        if (c != '=')
            ThrowInvalidXml(XmlThrow.InvalidCharacterFoundExpectingEqual);

        c = ReadNext();
        SkipSpaces(ref c);
        line = _line;
        column = _column;
        var version = ParseAttributeValue(c);
        if (!version.StartsWith("1.") || version.Length == 2 || version.Slice(2).ContainsAnyExceptInRange('0', '9'))
            XmlThrowHelper.ThrowInvalidXml(XmlThrow.InvalidVersion, line, column);

        var versionBuffer = _buffer;

        c = ReadNext();
        var hasSpaces = SkipSpaces(ref c);

        ReadOnlySpan<char> encoding = ReadOnlySpan<char>.Empty;
        var encodingBuffer = _buffer;

        // Parse Encoding
        if (c == 'e')
        {
            if (!hasSpaces)
                ThrowInvalidXml(XmlThrow.InvalidCharacterAfterVersionExpectingWhitespace);

            int indexEncoding = _length;

            line = _line;
            column = _column;
            if (!TryParseName(ref c) || !GetTextSpan(indexEncoding).SequenceEqual("encoding".AsSpan()))
                XmlThrowHelper.ThrowInvalidXml(XmlThrow.InvalidProcessingInstructionExpectingEncodingAttribute, line, column);

            SkipSpaces(ref c);
            if (c != '=')
                ThrowInvalidXml(XmlThrow.InvalidCharacterFoundAfterEncodingExpectingEqual);

            c = ReadNext();
            SkipSpaces(ref c);
            line = _line;
            column = _column;
            encoding = ParseAttributeValue(c);

            // [81]    EncName    ::=    [A-Za-z] ([A-Za-z0-9._] | '-')*
            if (!IsEncodingName(encoding))
                XmlThrowHelper.ThrowInvalidXml(XmlThrow.InvalidEncodingName, line, column);

            // 4.3.3: it is a fatal error when the encoding cannot be processed or is not that of the document
            if (!_stream.IsDeclaredEncodingSupported)
                XmlThrowHelper.ThrowInvalidXml(XmlThrow.UnsupportedEncoding, line, column);

            encodingBuffer = _buffer;

            c = ReadNext();
            hasSpaces = SkipSpaces(ref c);
        }

        ReadOnlySpan<char> standalone = ReadOnlySpan<char>.Empty;
        if (c == 's')
        {
            if (!hasSpaces)
                ThrowInvalidXml(XmlThrow.InvalidCharacterFoundExpectingWhitespace);

            int indexStandalone = _length;

            line = _line;
            column = _column;
            SkipSpaces(ref c);
            if (!TryParseName(ref c) || !GetTextSpan(indexStandalone).SequenceEqual("standalone".AsSpan()))
                XmlThrowHelper.ThrowInvalidXml(XmlThrow.InvalidInstructionExpectingStandaloneAttribute, line, column);

            if (c != '=')
                ThrowInvalidXml(XmlThrow.InvalidCharacterFoundAfterStandaloneExpectingEqual);

            c = ReadNext();
            SkipSpaces(ref c);
            line = _line;
            column = _column;
            standalone = ParseAttributeValue(c);

            // [32]    SDDecl    ::=    S 'standalone' Eq (("'" ('yes' | 'no') "'") | ('"' ('yes' | 'no') '"'))
            if (standalone is not ("yes" or "no"))
                XmlThrowHelper.ThrowInvalidXml(XmlThrow.InvalidStandalone, line, column);

            c = ReadNext();
            SkipSpaces(ref c);
        }

        if (c != '?')
            ThrowInvalidXml(XmlThrow.InvalidCharacterFoundExpectingQuestionGreaterThan);
        c = ReadNext();

        if (c != '>')
            ThrowInvalidXml(XmlThrow.InvalidCharacterFoundExpectingQuestionGreaterThan);

        // The next values can have grown the buffer and returned the previous one to the pool
        version = InCurrentBuffer(version, versionBuffer);
        encoding = InCurrentBuffer(encoding, encodingBuffer);
        _handler.OnXmlDeclaration(version, encoding, standalone, startLine, startColumn);
        ClearCharacterBuffer();
    }

    private static bool IsEncodingName(ReadOnlySpan<char> name)
    {
        if (name.IsEmpty || !char.IsAsciiLetter(name[0]))
            return false;

        foreach (var c in name)
        {
            if (!char.IsAsciiLetterOrDigit(c) && c is not ('.' or '_' or '-'))
                return false;
        }

        return true;
    }

    /// <summary>
    /// Gets <paramref name="span"/> from the current buffer if it is in <paramref name="previousBuffer"/>, a buffer that a resize replaced.
    /// A resize keeps the characters at the same positions.
    /// </summary>
    private ReadOnlySpan<char> InCurrentBuffer(ReadOnlySpan<char> span, char[] previousBuffer)
    {
        if (!ReferenceEquals(previousBuffer, _buffer) && previousBuffer.AsSpan().Overlaps(span, out var offset))
        {
            return new ReadOnlySpan<char>(_buffer, offset, span.Length);
        }

        return span;
    }

    private bool HasElementsInStack => _lastNameStackIndex > 0;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private ReadOnlySpan<char> PopTagName()
    {
        var buffer = _buffer;
        var length = _length;
        Debug.Assert(length - 2 >= 0);
        // The name length is stored as two characters, low 16 bits first (see AppendInt).
        var nameLength = buffer[length - 2] | (buffer[length - 1] << 16);
        var lastNameIndex = length - nameLength - 2;
        _length = lastNameIndex;
        _lastNameStackIndex = lastNameIndex;
        return new ReadOnlySpan<char>(buffer, lastNameIndex, nameLength);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void Resize(int minSizeAdd = 1)
    {
        var buffer = _buffer;
        var length = _length;
        var newBuffer = ArrayPool<char>.Shared.Rent(Math.Max(buffer.Length * 2, buffer.Length + minSizeAdd));
        Array.Copy(buffer, newBuffer, length);
        ArrayPool<char>.Shared.Return(buffer);
        _buffer = newBuffer;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void AppendCharacter(char c)
    {
        var charBuffer = _buffer;
        var charBufferLength = _length;
        if ((uint)charBufferLength < (uint)charBuffer.Length)
        {
            charBuffer[charBufferLength] = c;
            _length = charBufferLength + 1;
        }
        else
        {
            AppendCharacterAfterResize(c);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void AppendCharacterAfterResize(char c)
    {
        Resize();
        _buffer[_length++] = c;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void AppendInt(int value)
    {
        var buffer = _buffer;
        var length = _length;
        if (length + 2 > buffer.Length)
        {
            Resize(2);
            buffer = _buffer;
        }

        buffer[length] = (char)value;
        buffer[length + 1] = (char)(value >> 16);
        _length = length + 2;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void AppendValidRune(Rune rune)
    {
        if (rune.IsBmp)
        {
            AppendCharacter((char)rune.Value);
        }
        else
        {
            var highSurrogate = (char)(0xD7C0 + (rune.Value >> 10));
            var lowSurrogate = (char)(0xDC00 + (rune.Value & 0x3FF));
            AppendCharacter(highSurrogate);
            AppendCharacter(lowSurrogate);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void AppendCharacters(Vector128<ushort> span)
    {
        var charBuffer = _buffer;
        var charBufferLength = _length;
        if (SpanRange.Fits(charBufferLength, Vector128<ushort>.Count, charBuffer.Length))
        {
            span.CopyTo(MemoryMarshal.Cast<char, ushort>(charBuffer.AsSpan(charBufferLength, Vector128<ushort>.Count)));
            _length = charBufferLength + Vector128<ushort>.Count;
        }
        else
        {
            AppendCharactersAfterResize(span);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void AppendCharactersAfterResize(Vector128<ushort> span)
    {
        Resize(Vector128<ushort>.Count);
        span.CopyTo(MemoryMarshal.Cast<char, ushort>(_buffer.AsSpan(_length, Vector128<ushort>.Count)));
        _length += Vector128<ushort>.Count;
    }


    /// <summary>
    /// Appends a character of a text, a CDATA section or a comment, which starts in the buffer after the names of the open elements.
    /// Unlike <see cref="AppendCharacter"/>, this can reuse the buffer for long content of a string input (see <see cref="StartOrExtendSlice"/>).
    /// <see cref="MarkContentChanged"/> must come before a character that is not the next character of the content in the input.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void AppendContent(char c)
    {
        var charBuffer = _buffer;
        var charBufferLength = _length;
        if ((uint)charBufferLength < (uint)charBuffer.Length)
        {
            charBuffer[charBufferLength] = c;
            _length = charBufferLength + 1;
        }
        else
        {
            AppendContentSlow(c, _lastNameStackIndex);
        }
    }

    /// <summary>
    /// Appends a character of the content that starts at the buffer position <paramref name="contentStart"/>.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void AppendContent(char c, int contentStart)
    {
        var charBuffer = _buffer;
        var charBufferLength = _length;
        if ((uint)charBufferLength < (uint)charBuffer.Length)
        {
            charBuffer[charBufferLength] = c;
            _length = charBufferLength + 1;
        }
        else
        {
            AppendContentSlow(c, contentStart);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void AppendContentSlow(char c, int contentStart)
    {
        if (!StartOrExtendSlice(contentStart, false))
        {
            Resize();
        }

        _buffer[_length++] = c;
    }

    /// <summary>
    /// Appends characters of a text, a CDATA section or a comment. They must be the input at the current position.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void AppendContent(Vector128<ushort> span)
    {
        var charBuffer = _buffer;
        var charBufferLength = _length;
        if (SpanRange.Fits(charBufferLength, Vector128<ushort>.Count, charBuffer.Length))
        {
            span.CopyTo(MemoryMarshal.Cast<char, ushort>(charBuffer.AsSpan(charBufferLength, Vector128<ushort>.Count)));
            _length = charBufferLength + Vector128<ushort>.Count;
        }
        else
        {
            AppendContentSlow(span, _lastNameStackIndex);
        }
    }

    /// <summary>
    /// Appends characters of the content that starts at the buffer position <paramref name="contentStart"/>.
    /// They must be the input at the current position.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void AppendContent(Vector128<ushort> span, int contentStart)
    {
        var charBuffer = _buffer;
        var charBufferLength = _length;
        if (SpanRange.Fits(charBufferLength, Vector128<ushort>.Count, charBuffer.Length))
        {
            span.CopyTo(MemoryMarshal.Cast<char, ushort>(charBuffer.AsSpan(charBufferLength, Vector128<ushort>.Count)));
            _length = charBufferLength + Vector128<ushort>.Count;
        }
        else
        {
            AppendContentSlow(span, contentStart);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void AppendContentSlow(Vector128<ushort> span, int contentStart)
    {
        // The characters are the input at the current position
        if (!StartOrExtendSlice(contentStart, true))
        {
            Resize(Vector128<ushort>.Count);
        }

        span.CopyTo(MemoryMarshal.Cast<char, ushort>(_buffer.AsSpan(_length, Vector128<ushort>.Count)));
        _length += Vector128<ushort>.Count;
    }

    /// <summary>
    /// Appends characters of the content that starts at the buffer position <paramref name="contentStart"/>.
    /// They must be the input at the current position.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void AppendContent(Vector256<ushort> span, int contentStart)
    {
        var charBuffer = _buffer;
        var charBufferLength = _length;
        if (SpanRange.Fits(charBufferLength, Vector256<ushort>.Count, charBuffer.Length))
        {
            span.CopyTo(MemoryMarshal.Cast<char, ushort>(charBuffer.AsSpan(charBufferLength, Vector256<ushort>.Count)));
            _length = charBufferLength + Vector256<ushort>.Count;
        }
        else
        {
            AppendContentSlow(span, contentStart);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void AppendContentSlow(Vector256<ushort> span, int contentStart)
    {
        // The characters are the input at the current position
        if (!StartOrExtendSlice(contentStart, true))
        {
            Resize(Vector256<ushort>.Count);
        }

        span.CopyTo(MemoryMarshal.Cast<char, ushort>(_buffer.AsSpan(_length, Vector256<ushort>.Count)));
        _length += Vector256<ushort>.Count;
    }

    /// <summary>
    /// Frees the full buffer from the part of the content in progress that it holds, when the input is a string and the
    /// content is the same as in the input: no reference and no normalized line end changed it. The content up to there
    /// is then the slice of the input from <see cref="_sliceStart"/> to <see cref="_sliceEnd"/>, and the buffer takes
    /// the next part. So the buffer does not grow for a long content, and the parser gives it as a slice of the input.
    /// </summary>
    /// <remarks>
    /// The appends, which are the hot path, do not know the slice: they write to the buffer, for all inputs. The parser
    /// keeps nothing at the start of a content either. The slice starts here, with a content that is already long, and
    /// only when the characters to append are the input at the current position: all the characters of the content are
    /// then in the buffer, so the content starts in the input as many characters before the current position.
    /// </remarks>
    /// <param name="contentStart">The position in the buffer where the content in progress starts.</param>
    /// <param name="appendsInput"><c>true</c> if the characters to append are the input at the current position.</param>
    /// <returns><c>true</c> if the buffer is free again from <paramref name="contentStart"/>; <c>false</c> if the buffer must grow.</returns>
    private bool StartOrExtendSlice(int contentStart, bool appendsInput)
    {
        if (!_stream.TryGetText(out var text, out var index))
        {
            return false;
        }

        var sliceEnd = _sliceEnd;
        var length = _length - contentStart;
        if (sliceEnd >= 0)
        {
            Debug.Assert(contentStart == _sliceBufferStart);
        }
        else if (sliceEnd == NoSlice && appendsInput && length >= MinSliceLength)
        {
            // The first part of a slice is long, and so is the room for each next part
            sliceEnd = index - length;
            _sliceStart = sliceEnd;
            _sliceBufferStart = contentStart;
        }
        else
        {
            return false;
        }

        Debug.Assert(text.AsSpan(sliceEnd, length).SequenceEqual(_buffer.AsSpan(contentStart, length)), "The content is not the same as in the input");
        _sliceEnd = sliceEnd + length;
        _length = contentStart;
        return true;
    }

    /// <summary>
    /// Tells that the content in progress is no longer the same as in the input: the parser appends next a character that
    /// is not the next character of the content in the input, for a reference or a normalized line end.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void MarkContentChanged()
    {
        if (_stream.TryGetText(out _, out _))
        {
            if (_sliceEnd >= 0)
            {
                CopySlice();
            }

            _sliceEnd = ContentChanged;
        }
    }

    /// <summary>
    /// Copies the slice of the content in progress into the buffer, in front of the part that the buffer holds.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void CopySlice()
    {
        _stream.TryGetText(out var text, out _);
        var slice = text.AsSpan(_sliceStart, _sliceEnd - _sliceStart);
        if (slice.Length > _buffer.Length - _length)
        {
            Resize(slice.Length);
        }

        var buffer = _buffer;
        var contentStart = _sliceBufferStart;
        buffer.AsSpan(contentStart, _length - contentStart).CopyTo(buffer.AsSpan(contentStart + slice.Length));
        slice.CopyTo(buffer.AsSpan(contentStart));
        _length += slice.Length;
    }

    /// <summary>
    /// Gets the content that started at the buffer position <paramref name="index"/>, and ends it.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private ReadOnlySpan<char> GetContentSpan(int index)
    {
        if (_stream.TryGetText(out _, out _))
        {
            var sliceEnd = _sliceEnd;
            if (sliceEnd != NoSlice)
            {
                _sliceEnd = NoSlice;
                if (sliceEnd >= 0)
                {
                    return EndSlice(sliceEnd);
                }
            }
        }

        return GetTextSpan(index);
    }

    /// <summary>
    /// Gets the content in progress: its slice of the input string with the part that the buffer holds, which is the same in the input.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private ReadOnlySpan<char> EndSlice(int sliceEnd)
    {
        _stream.TryGetText(out var text, out _);
        var contentStart = _sliceBufferStart;
        var length = _length - contentStart;
        Debug.Assert(text.AsSpan(sliceEnd, length).SequenceEqual(_buffer.AsSpan(contentStart, length)), "The content is not the same as in the input");
        _length = contentStart;
        return text.AsSpan(_sliceStart, sliceEnd + length - _sliceStart);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void ClearCharacterBuffer()
    {
        _length = _lastNameStackIndex;
    }

    private void FlushCharacterBuffer()
    {
        var lastNameStackIndex = _lastNameStackIndex;
        var text = GetContentSpan(lastNameStackIndex);
        if (text.Length > 0)
        {
            // [27] Misc ::= Comment | PI | S, so only whitespace is allowed outside the root element
            if (_rejectFragments && !HasElementsInStack && text.ContainsAnyExcept(" \t\r\n"))
                ThrowTextOutsideRootElement(text);

            _handler.OnText(text, _contentLine, _contentColumn);
            _length = lastNameStackIndex;
        }
    }

    /// <summary>
    /// Reports the first character of <paramref name="text"/>, a text outside the root element, that is not whitespace.
    /// </summary>
    [DoesNotReturn]
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void ThrowTextOutsideRootElement(ReadOnlySpan<char> text)
    {
        // Line ends of the text are normalized to \n, and only whitespace comes before the reported character,
        // so each character before it on its line is one column.
        var index = text.IndexOfAnyExcept(" \t\r\n");
        var before = text.Slice(0, index);
        var lineCount = before.Count('\n');
        var line = _contentLine + lineCount;
        var column = lineCount == 0 ? _contentColumn + index : index - (before.LastIndexOf('\n') + 1);
        XmlThrowHelper.ThrowInvalidXml(XmlThrow.InvalidTextOutsideRootElement, line, column);
    }

    /// <summary>
    /// Reports a reference outside the root element, after the text before it, which can have an error of its own.
    /// </summary>
    [DoesNotReturn]
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void ThrowReferenceOutsideRootElement()
    {
        var line = _line;
        var column = _column;
        FlushCharacterBuffer();
        XmlThrowHelper.ThrowInvalidXml(XmlThrow.InvalidTextOutsideRootElement, line, column);
    }

    [DoesNotReturn]
    private void ThrowInvalidEndOfXmlStream()
        => XmlThrowHelper.ThrowInvalidXml(XmlThrow.InvalidEndOfXMLStream, _line, _column);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private char ReadNext()
    {
        _column++;

        char c = default;
        if (!_stream.TryReadNext(ref c))
            ThrowInvalidEndOfXmlStream();
        return c;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private char ReadLowSurrogate()
    {
        char c = default;
        if (!_stream.TryReadNext(ref c))
            ThrowInvalidEndOfXmlStream();

        if (!char.IsLowSurrogate(c))
            ThrowInvalidXml(XmlThrow.InvalidCharacterFoundExpectingLowSurrogate);

        return c;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool TryReadNext(ref char c)
    {
        _column++;
        return _stream.TryReadNext(ref c);
    }

    [DoesNotReturn]
    private void ThrowInvalidXml(XmlThrow xmlThrow)
        => XmlThrowHelper.ThrowInvalidXml(xmlThrow, _line, _column);
}
