// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System;
using System.IO;
using System.Text;

namespace TurboXml;

/// <summary>
/// Parsing options for the <see cref="XmlParser"/> class.
/// </summary>
/// <param name="Encoding">Force using this encoding when parsing a stream. A byte order mark at the start of the stream is skipped. By default, TurboXml will detect the encoding by following the XML specs: from a byte order mark, the first bytes or the XML declaration.</param>
public readonly record struct XmlParserOptions(Encoding? Encoding = null)
{
    /// <summary>
    /// Default constructor.
    /// </summary>
    public XmlParserOptions() : this(null)
    {
    }

    /// <summary>Force using this encoding when parsing a stream. A byte order mark at the start of the stream is skipped. By default, TurboXml will detect the encoding by following the XML specs: from a byte order mark, the first bytes or the XML declaration.</summary>
    public Encoding? Encoding { get; init; } = Encoding;

    /// <summary>
    /// Gets whether document type declarations are accepted and ignored.
    /// </summary>
    /// <remarks>
    /// The default value is <see langword="false"/>, which rejects document type declarations. When <see langword="true"/>,
    /// TurboXml skips the declaration without fetching external resources, processing DTD declarations, or expanding custom entities.
    /// </remarks>
    public bool IgnoreDtd { get; init; }

    /// <summary>
    /// Gets whether XML fragments are rejected.
    /// </summary>
    /// <remarks>
    /// The default value is <see langword="false"/>, which accepts XML fragments: no root element, more than one root element,
    /// or character data outside the root element. When <see langword="true"/>, TurboXml reports an error for each of them,
    /// as the production <c>document</c> of the XML specification requires. Whitespace outside the root element is still reported as text.
    /// </remarks>
    public bool RejectFragments { get; init; }

    /// <summary>
    /// Gets whether bytes of a stream that are not valid in its encoding are rejected.
    /// </summary>
    /// <remarks>
    /// The default value is <see langword="false"/>, which replaces them as the encoding does, usually by U+FFFD. When <see langword="true"/>,
    /// TurboXml reports an error at their position, as section 4.3.3 of the XML specification requires. This replaces the decoder fallback of <see cref="Encoding"/>.
    /// </remarks>
    public bool RejectInvalidBytes { get; init; }
}

/// <summary>
/// The TurboXML main parser. Use the static methods to parse XML from a string or a stream.
/// </summary>
public static class XmlParser
{
    /// <summary>
    /// Parses the specified XML stream using the specified handler.
    /// </summary>
    /// <typeparam name="TXmlHandler">The type of the XML handler.</typeparam>
    /// <param name="stream">The XML stream to parse.</param>
    /// <param name="handler">The handler to use to parse the XML.</param>
    public static void Parse<TXmlHandler>(Stream stream, TXmlHandler handler)
        where TXmlHandler : class, IXmlReadHandler
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(handler);

        var charProvider = new StreamCharProvider(stream, default);
        try
        {
            using var parser = new XmlParserInternal<TXmlHandler, StreamCharProvider>(ref handler, ref charProvider, default);
            parser.Parse();
        }
        finally
        {
            charProvider.Dispose();
        }
    }

    /// <summary>
    /// Parses the specified XML stream using the specified handler.
    /// </summary>
    /// <typeparam name="TXmlHandler">The type of the XML handler.</typeparam>
    /// <param name="stream">The XML stream to parse.</param>
    /// <param name="handler">The handler to use to parse the XML.</param>
    public static void Parse<TXmlHandler>(Stream stream, ref TXmlHandler handler)
        where TXmlHandler : struct, IXmlReadHandler
    {
        ArgumentNullException.ThrowIfNull(stream);

        var charProvider = new StreamCharProvider(stream, default);
        try
        {
            using var parser = new XmlParserInternal<TXmlHandler, StreamCharProvider>(ref handler, ref charProvider, default);
            parser.Parse();
        }
        finally
        {
            charProvider.Dispose();
        }
    }

    /// <summary>
    /// Parses the specified XML string using the specified handler.
    /// </summary>
    /// <typeparam name="TXmlHandler">The type of the XML handler.</typeparam>
    /// <param name="text">The XML text to parse.</param>
    /// <param name="handler">The handler to use to parse the XML.</param>
    public static void Parse<TXmlHandler>(string text, TXmlHandler handler)
        where TXmlHandler : class, IXmlReadHandler
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(handler);

        var charProvider = new StringCharProvider(text);
        using var parser = new XmlParserInternal<TXmlHandler, StringCharProvider>(ref handler, ref charProvider, default);
        parser.Parse();
    }

    /// <summary>
    /// Parses the specified XML string using the specified handler.
    /// </summary>
    /// <typeparam name="TXmlHandler">The type of the XML handler.</typeparam>
    /// <param name="text">The XML text to parse.</param>
    /// <param name="handler">The handler to use to parse the XML.</param>
    public static void Parse<TXmlHandler>(string text, ref TXmlHandler handler)
        where TXmlHandler : struct, IXmlReadHandler
    {
        ArgumentNullException.ThrowIfNull(text);

        var charProvider = new StringCharProvider(text);
        using var parser = new XmlParserInternal<TXmlHandler, StringCharProvider>(ref handler, ref charProvider, default);
        parser.Parse();
    }

    /// <summary>
    /// Parses the specified XML stream using the specified handler.
    /// </summary>
    /// <typeparam name="TXmlHandler">The type of the XML handler.</typeparam>
    /// <param name="stream">The XML stream to parse.</param>
    /// <param name="handler">The handler to use to parse the XML.</param>
    /// <param name="options">The options to use to parse the XML.</param>
    public static void Parse<TXmlHandler>(Stream stream, TXmlHandler handler, XmlParserOptions options)
        where TXmlHandler : class, IXmlReadHandler
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(handler);
        
        var charProvider = new StreamCharProvider(stream, options);
        try
        {
            using var parser = new XmlParserInternal<TXmlHandler, StreamCharProvider>(ref handler, ref charProvider, options);
            parser.Parse();
        }
        finally
        {
            charProvider.Dispose();
        }
    }

    /// <summary>
    /// Parses the specified XML stream using the specified handler.
    /// </summary>
    /// <typeparam name="TXmlHandler">The type of the XML handler.</typeparam>
    /// <param name="stream">The XML stream to parse.</param>
    /// <param name="handler">The handler to use to parse the XML.</param>
    /// <param name="options">The options to use to parse the XML.</param>
    public static void Parse<TXmlHandler>(Stream stream, ref TXmlHandler handler, XmlParserOptions options) where TXmlHandler : struct, IXmlReadHandler
    {
        ArgumentNullException.ThrowIfNull(stream);

        var charProvider = new StreamCharProvider(stream, options);
        try
        {
            using var parser = new XmlParserInternal<TXmlHandler, StreamCharProvider>(ref handler, ref charProvider, options);
            parser.Parse();
        }
        finally
        {
            charProvider.Dispose();
        }
    }

    /// <summary>
    /// Parses the specified XML string using the specified handler and options.
    /// </summary>
    /// <typeparam name="TXmlHandler">The type of the XML handler.</typeparam>
    /// <param name="text">The XML text to parse.</param>
    /// <param name="handler">The handler to use to parse the XML.</param>
    /// <param name="options">The options to use to parse the XML.</param>
    public static void Parse<TXmlHandler>(string text, TXmlHandler handler, XmlParserOptions options)
        where TXmlHandler : class, IXmlReadHandler
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(handler);

        var charProvider = new StringCharProvider(text);
        using var parser = new XmlParserInternal<TXmlHandler, StringCharProvider>(ref handler, ref charProvider, options);
        parser.Parse();
    }

    /// <summary>
    /// Parses the specified XML string using the specified handler and options.
    /// </summary>
    /// <typeparam name="TXmlHandler">The type of the XML handler.</typeparam>
    /// <param name="text">The XML text to parse.</param>
    /// <param name="handler">The handler to use to parse the XML.</param>
    /// <param name="options">The options to use to parse the XML.</param>
    public static void Parse<TXmlHandler>(string text, ref TXmlHandler handler, XmlParserOptions options)
        where TXmlHandler : struct, IXmlReadHandler
    {
        ArgumentNullException.ThrowIfNull(text);

        var charProvider = new StringCharProvider(text);
        using var parser = new XmlParserInternal<TXmlHandler, StringCharProvider>(ref handler, ref charProvider, options);
        parser.Parse();
    }
}
