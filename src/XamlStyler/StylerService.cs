// (c) Xavalon. All rights reserved.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using Xavalon.XamlStyler.DocumentManipulation;
using Xavalon.XamlStyler.DocumentProcessors;
using Xavalon.XamlStyler.Extensions;
using Xavalon.XamlStyler.MarkupExtensions.Formatter;
using Xavalon.XamlStyler.MarkupExtensions.Parser;
using Xavalon.XamlStyler.Model;
using Xavalon.XamlStyler.Options;
using Xavalon.XamlStyler.Services;

namespace Xavalon.XamlStyler
{

    public class StylerService
    {
        private readonly string[] ignoredNamespacesInOrdering = new string[]
        {
            "http://schemas.microsoft.com/expression/blend/2008",
            "http://xamarin.com/schemas/2014/forms/design",
        };

        // .NET MAUI can declare the "x" prefix implicitly, so documents may use it without an xmlns:x attribute.
        // Such a prefix is bound to this placeholder while processing. It is never written to the output.
        private const string ImplicitPrefix = "x";
        private const string ImplicitNamespace = "xamlstyler:implicit";

        private readonly DocumentManipulationService documentManipulationService;
        private readonly IStylerOptions options;
        private readonly XamlLanguageOptions xamlLanguageOptions;
        private readonly XmlEscapingService xmlEscapingService;
        private Dictionary<XmlNodeType, IDocumentProcessor> documentProcessors;

        public StylerService(IStylerOptions options, XamlLanguageOptions xamlLanguageOptions)
        {
            this.xmlEscapingService = new XmlEscapingService();
            this.documentManipulationService = new DocumentManipulationService(options);
            this.options = options;
            this.xamlLanguageOptions = xamlLanguageOptions;
        }

        /// <summary>
        /// Execute styling from string input
        /// </summary>
        /// <param name="xamlSource"></param>
        /// <returns></returns>
        public string StyleDocument(string xamlSource)
        {
            string xamlOutput = xamlSource;

            if (this.documentManipulationService.AllowProcessing)
            {
                // Escape all xml entity references to ensure that they are output exactly as given.
                var escapedDocument = this.xmlEscapingService.EscapeDocument(xamlSource);

                // Parse XDocument.
                var xDocument = this.ParseDocument(escapedDocument);

                // Manipulate the document tree.
                var manipulatedDocument = this.RemoveImplicitNamespace(this.documentManipulationService.ManipulateDocument(xDocument));

                // Find ignored namespaces in document.
                var ignoredNamespacesPrefixes = this.FindIgnoredNamespaces(manipulatedDocument);

                // Once we have ignored namespaces from first element,
                // we can apply styler configuration.
                this.ApplyOptions(ignoredNamespacesPrefixes, options.IgnoreDesignTimeReferencePrefix);

                // Format it to a string.
                var format = this.Format(manipulatedDocument);

                // Restore escaped xml entity references.
                xamlOutput = this.xmlEscapingService.UnescapeDocument(format);
            }

            return xamlOutput;
        }

        private XDocument ParseDocument(string xamlSource)
        {
            using (var sourceReader = new StringReader(xamlSource))
            {
                // Same settings as XDocument.Parse.
                var settings = new XmlReaderSettings
                {
                    DtdProcessing = DtdProcessing.Parse,
                    MaxCharactersFromEntities = 10000000,
                };

                using (XmlReader xmlReader = this.CreateXmlReader(sourceReader, settings))
                {
                    var xDocument = XDocument.Load(xmlReader, LoadOptions.PreserveWhitespace);

                    var usesImplicitNamespace = xDocument.Descendants().Any(
                        element => (element.Name.NamespaceName == ImplicitNamespace)
                            || element.Attributes().Any(attribute => attribute.Name.NamespaceName == ImplicitNamespace));

                    if (usesImplicitNamespace)
                    {
                        // Without a declaration, the prefix would be renamed when the document is converted to a string.
                        xDocument.Root.Add(new XAttribute(XNamespace.Xmlns + ImplicitPrefix, ImplicitNamespace));
                    }

                    return xDocument;
                }
            }
        }

        private string RemoveImplicitNamespace(string xamlSource)
        {
            var declaration = $" xmlns:{ImplicitPrefix}=\"{ImplicitNamespace}\"";
            var index = xamlSource.IndexOf(declaration, StringComparison.Ordinal);
            return (index < 0) ? xamlSource : xamlSource.Remove(index, declaration.Length);
        }

        private XmlReader CreateXmlReader(TextReader sourceReader, XmlReaderSettings settings = null)
        {
            // A declaration in the document takes precedence over this one.
            var namespaceManager = new XmlNamespaceManager(new NameTable());
            namespaceManager.AddNamespace(ImplicitPrefix, ImplicitNamespace);

            var parserContext = new XmlParserContext(null, namespaceManager, null, XmlSpace.None);
            return XmlReader.Create(sourceReader, settings, parserContext);
        }

        private void ApplyOptions(IList<string> ignoredNamespacesPrefixes, bool ignoreDesignTimeReferencePrefix)
        {
            var indentService = new IndentService(options);
            var markupExtensionFormatter = new MarkupExtensionFormatter(options.NoNewLineMarkupExtensions.ToList());
            var attributeInfoFactory = new AttributeInfoFactory(new MarkupExtensionParser(), new AttributeOrderRules(options), ignoredNamespacesPrefixes, ignoreDesignTimeReferencePrefix);
            var attributeInfoFormatter = new AttributeInfoFormatter(markupExtensionFormatter, indentService);

            this.documentProcessors = new Dictionary<XmlNodeType, IDocumentProcessor>
            {
                // { XmlNodeType.None, null },
                { XmlNodeType.Element, new ElementDocumentProcessor(options, xamlLanguageOptions, attributeInfoFactory, attributeInfoFormatter, indentService, xmlEscapingService) },
                // { XmlNodeType.Attribute, null },
                { XmlNodeType.Text, new TextDocumentProcessor(indentService) },
                { XmlNodeType.CDATA, new CDATADocumentProcessor(indentService) },
                // { XmlNodeType.EntityReference, null },
                // { XmlNodeType.Entity, null },
                { XmlNodeType.ProcessingInstruction, new ProcessInstructionDocumentProcessor(indentService) },
                { XmlNodeType.Comment, new CommentDocumentProcessor(options, indentService) },
                // { XmlNodeType.Document, null },
                // { XmlNodeType.DocumentType, null },
                // { XmlNodeType.DocumentFragment, null },
                // { XmlNodeType.Notation, null },
                { XmlNodeType.Whitespace, new WhitespaceDocumentProcessor() },
                { XmlNodeType.SignificantWhitespace, new SignificantWhitespaceDocumentProcessor() },
                { XmlNodeType.EndElement, new EndElementDocumentProcessor(options,indentService) },
                // { XmlNodeType.EndEntity, null },
                // ignoring xml declarations for Xamarin support
                { XmlNodeType.XmlDeclaration, new XmlDeclarationDocumentProcessor() }
            };
        }

        /// <summary>
        /// Reads XML file's first node and processes its attributes in order to find
        /// ignored namespaces.
        /// </summary>
        /// <param name="xamlSource">XAML file content</param>
        /// <returns></returns>
        private IList<string> FindIgnoredNamespaces(string xamlSource)
        {
            using (var sourceReader = new StringReader(xamlSource))
            {
                using (XmlReader xmlReader = this.CreateXmlReader(sourceReader))
                {
                    // Try read first element
                    while (!xmlReader.Read() || xmlReader.NodeType != XmlNodeType.Element) { }
                    // Did not find any elements.
                    if (xmlReader.EOF)
                    {
                        return Array.Empty<string>();
                    }
                    // Try to move to first attribute.
                    if (!xmlReader.MoveToFirstAttribute())
                    {
                        // First element do not have any attributes.
                        return Array.Empty<string>();
                    }

                    IList<string> ignoredNamespacesPrefixes = new List<string>();
                    while (xmlReader.MoveToNextAttribute())
                    {
                        // Full namespace URI, it's stored in Value property.
                        var prefix = xmlReader.LocalName;
                        var namespaceUri = xmlReader.Value.Replace($"[{prefix}]", "");

                        if (ignoredNamespacesInOrdering.Contains(namespaceUri))
                        {
                            ignoredNamespacesPrefixes.Add(prefix);
                        }
                    }

                    return ignoredNamespacesPrefixes;
                }
            }
        }

        private string Format(string xamlSource)
        {
            StringBuilder output = new StringBuilder();

            using (var sourceReader = new StringReader(xamlSource))
            {
                using (XmlReader xmlReader = this.CreateXmlReader(sourceReader))
                {
                    var elementProcessContext = new ElementProcessContext();

                    while (xmlReader.Read())
                    {
                        IDocumentProcessor processor;
                        if (this.documentProcessors.TryGetValue(xmlReader.NodeType, out processor))
                        {
                            processor.Process(xmlReader, output, elementProcessContext);
                        }
                        else
                        {
                            Trace.WriteLine($"Unprocessed NodeType: {xmlReader.NodeType} Name: {xmlReader.Name} Value: {xmlReader.Value}");
                        }
                    }
                }
            }

            return output.ToString();
        }
    }
}