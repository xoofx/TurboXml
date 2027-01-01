// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System;
using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Text;

namespace TurboXml;

/// <summary>
/// Provides characters from a stream.
/// </summary>
internal struct StreamCharProvider : ICharProvider, IDisposable
{
    private Stream _stream;
    private Decoder _decoder;
    private readonly byte[] _buffer;
    private int _bufferOffset;
    private readonly char[] _text;
    private int _length;
    private nint _index;

    /// <summary>
    /// The number of bytes at the start of the stream in which an XML declaration is searched for its encoding. It must be smaller than the buffer.
    /// </summary>
    private const int MaxDeclarationLength = 1024;

    public StreamCharProvider(Stream stream, XmlParserOptions options)
    {
        _stream = stream;
        _buffer = ArrayPool<byte>.Shared.Rent(16384);
        _length = 0;
        _index = 0;
        _bufferOffset = 0;
        IsDeclaredEncodingSupported = true;

        var encoding = options.Encoding;
        var byteOrderMarkLength = 0;
        if (encoding is null)
        {
            var detectedEncoding = DetectEncodingOrNull(stream, out byteOrderMarkLength);
            if (detectedEncoding != null)
            {
                encoding ??= detectedEncoding;
            }

            if (byteOrderMarkLength > 0)
            {
                _stream.Position += byteOrderMarkLength;
            }
            else if (encoding is null || encoding is UTF8Encoding)
            {
                // The characters of the declaration are the same in all encodings based on ASCII, and only the declaration tells which one it is
                encoding = ReadDeclaredEncodingOrNull();
            }

            encoding ??= Encoding.UTF8;
        }

        if (options.RejectInvalidBytes)
        {
            // U+FFFF is not an XML character, so the parser reports an error at its position wherever it is
            encoding = (Encoding)encoding.Clone();
            encoding.DecoderFallback = new DecoderReplacementFallback("\uFFFF");
        }

        _decoder = encoding.GetDecoder();
        _text = ArrayPool<char>.Shared.Rent(encoding.GetMaxCharCount(_buffer.Length));

        // When the encoding is given, or the detection did not skip a byte order mark, the decoder passes it as U+FEFF:
        // it is not part of the document (XML 1.0 appendix F), so skip it.
        if (byteOrderMarkLength == 0)
        {
            FillBuffer();
            if (_length > 0 && _text[0] == '\uFEFF')
            {
                _index = 1;
            }
        }
    }

    public bool IsDeclaredEncodingSupported { get; private set; }

    /// <summary>
    /// Reads the start of the stream and gets the encoding of its XML declaration. The bytes stay in the buffer for <see cref="FillBuffer"/>.
    /// </summary>
    /// <returns>The encoding or null if there is no declaration, or if it has no encoding or not a supported one.</returns>
    private Encoding? ReadDeclaredEncodingOrNull()
    {
        var start = "<?xml"u8;
        ReadOnlySpan<byte> bytes;
        while (true)
        {
            var read = _stream.Read(_buffer, _bufferOffset, MaxDeclarationLength - _bufferOffset);
            _bufferOffset += read;
            bytes = _buffer.AsSpan(0, _bufferOffset);
            if (!bytes.StartsWith(start) && !start.StartsWith(bytes))
            {
                return null;
            }

            var end = bytes.IndexOf("?>"u8);
            if (end >= 0)
            {
                bytes = bytes.Slice(0, end);
                break;
            }

            if (read == 0)
            {
                break;
            }
        }

        // Without a whitespace it is a processing instruction, such as <?xml-stylesheet
        if (bytes.Length <= start.Length || !bytes.StartsWith(start) || !XmlChar.IsWhiteSpace((char)bytes[start.Length]) || !TryFindEncodingName(bytes.Slice(start.Length), out var name))
        {
            return null;
        }

        try
        {
            var encoding = Encoding.GetEncoding(Encoding.ASCII.GetString(name));

            // The declaration was found as ASCII, so an encoding that writes it otherwise, such as UTF-16, is not that of the document
            IsDeclaredEncodingSupported = encoding.GetBytes("<?xml").AsSpan().SequenceEqual(start);
            return IsDeclaredEncodingSupported ? encoding : null;
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException)
        {
            IsDeclaredEncodingSupported = false;
            return null;
        }
    }

    /// <summary>
    /// Finds the value of the attribute encoding. An invalid declaration is not reported here, but by the parser.
    /// </summary>
    private static bool TryFindEncodingName(ReadOnlySpan<byte> attributes, out ReadOnlySpan<byte> name)
    {
        var whitespace = " \t\r\n"u8;
        while (true)
        {
            name = default;
            var equal = attributes.IndexOf((byte)'=');
            if (equal < 0)
            {
                return false;
            }

            var attribute = attributes.Slice(0, equal).Trim(whitespace);
            attributes = attributes.Slice(equal + 1).TrimStart(whitespace);
            if (attributes.IsEmpty || attributes[0] is not ((byte)'"' or (byte)'\''))
            {
                return false;
            }

            var length = attributes.Slice(1).IndexOf(attributes[0]);
            if (length < 0)
            {
                return false;
            }

            name = attributes.Slice(1, length);
            if (attribute.SequenceEqual("encoding"u8))
            {
                return true;
            }

            attributes = attributes.Slice(length + 2);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryReadNext(ref char c)
    {
        var index = _index;
        if (index >= _length)
        {
            FillBuffer();
            index = 0;
            _index = index;

            if (_length <= 0)
            {
                return false;
            }
        }

        c = _text[index];
        _index = index + 1;
        return true;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void FillBuffer()
    {
        if (_length < 0)
        {
            return;
        }

        var buffer = _buffer;
        var text = _text;
        while (true)
        {
            var bufferOffset = _bufferOffset;
            var read = _stream.Read(buffer, bufferOffset, buffer.Length - bufferOffset);
            var byteCount = bufferOffset + read;

            // At the end of the stream, flush the decoder so that an incomplete character is decoded instead of dropped
            var isEndOfStream = read == 0;
            _decoder.Convert(buffer, 0, byteCount, text, 0, text.Length, isEndOfStream, out var bytesUsed, out var charsUsed, out _);

            // Keep the bytes not converted for the next read
            bufferOffset = byteCount - bytesUsed;
            if (bufferOffset > 0)
            {
                Buffer.BlockCopy(buffer, bytesUsed, buffer, 0, bufferOffset);
            }

            _bufferOffset = bufferOffset;

            if (charsUsed > 0)
            {
                _length = charsUsed;
                return;
            }

            if (isEndOfStream)
            {
                _length = -1;
                return;
            }

            // A read of only the first bytes of a multi-byte character decodes no character: read more
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryPreviewChar128(out Vector128<ushort> data)
    {
        var index = _index;
        if (index >= _length)
        {
            FillBuffer();
            index = 0;
            _index = index;
        }

        var text = _text;
        var start = (int)index;
        if (start + Vector128<ushort>.Count <= _length && SpanRange.Fits(start, Vector128<ushort>.Count, text.Length))
        {
            data = Vector128.Create(MemoryMarshal.Cast<char, ushort>(new ReadOnlySpan<char>(text, start, Vector128<ushort>.Count)));
            return true;
        }

        data = default;
        return false;
    }

    public bool TryPreviewChar256(out Vector256<ushort> data)
    {
        var index = _index;
        if (index >= _length)
        {
            FillBuffer();
            index = 0;
            _index = index;
        }

        var text = _text;
        var start = (int)index;
        if (start + Vector256<ushort>.Count <= _length && SpanRange.Fits(start, Vector256<ushort>.Count, text.Length))
        {
            data = Vector256.Create(MemoryMarshal.Cast<char, ushort>(new ReadOnlySpan<char>(text, start, Vector256<ushort>.Count)));
            return true;
        }

        data = default;
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Advance(int countChars)
    {
        _index += countChars;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryGetText([NotNullWhen(true)] out string? text, out int index)
    {
        text = null;
        index = 0;
        return false;
    }

    public void Dispose()
    {
        ArrayPool<byte>.Shared.Return(_buffer);
        ArrayPool<char>.Shared.Return(_text);
    }

    /// <summary>
    /// Detects the encoding of the specified stream.
    /// </summary>
    /// <param name="stream">The stream to detect encoding from.</param>
    /// <param name="offset">The offset to the stream to skip any BOM.</param>
    /// <returns>The detected encoding or null if no particular encoding detected.</returns>
    private static Encoding? DetectEncodingOrNull(Stream stream, out int offset)
    {
        // https://www.w3.org/TR/xml/#sec-guessing-no-ext-info
        Span<byte> buffer = stackalloc byte[4];
        var position = stream.Position;
        var length = stream.Read(buffer);
        stream.Position = position;
        offset = 0;

        if (length < 2)
        {
            return null;
        }

        // With a Byte Order Mark:
        if (length >= 3)
        {
            // UTF8
            if (buffer[0] == 0xEF && buffer[1] == 0xBB && buffer[2] == 0xBF)
            {
                offset = 3;
                return Encoding.UTF8;
            }
        }

        if (length < 4)
        {
            return null;
        }

        // UCS-4
        if (buffer[0] == 0x00 && buffer[1] == 0x00 && buffer[2] == 0xFE && buffer[3] == 0xFF)
        {
            offset = 4;
            return new UTF32Encoding(true, false);
        }

        if (buffer[0] == 0xFF && buffer[1] == 0xFE && buffer[2] == 0x00 && buffer[3] == 0x00)
        {
            offset = 4;
            return Encoding.UTF32;
        }

        // UTF-16
        if (buffer[0] == 0xFE && buffer[1] == 0xFF)
        {
            offset = 2;
            return Encoding.BigEndianUnicode;
        }

        if (buffer[0] == 0xFF && buffer[1] == 0xFE)
        {
            offset = 2;
            return Encoding.Unicode;
        }

        // Without a Byte Order Mark
        if (buffer[0] == 0x00 && buffer[1] == 0x00 && buffer[2] == 0x00 && buffer[3] == 0x3C)
        {
            return new UTF32Encoding(true, false);
        }

        if (buffer[0] == 0x3C && buffer[1] == 0x00 && buffer[2] == 0x00 && buffer[3] == 0x00)
        {
            return new UTF32Encoding(false, false);
        }

        // UTF-16 big-endian
        if (buffer[0] == 0x00 && buffer[1] == 0x3C && buffer[2] == 0x00 && buffer[3] == 0x3F)
        {
            return Encoding.BigEndianUnicode;
        }

        // UTF-16 little-endian
        if (buffer[0] == 0x3C && buffer[1] == 0x00 && buffer[2] == 0x3F && buffer[3] == 0x00)
        {
            return Encoding.Unicode;
        }

        // ASCII/UTF-8 little-endian
        if (buffer[0] == 0x3C && buffer[1] == 0x3F && buffer[2] == 0x78 && buffer[3] == 0x6D)
        {
            return Encoding.UTF8;
        }

        return null;
    }
}