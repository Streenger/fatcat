/*
 * This file is part of TinyOPDS server project
 * https://github.com/sensboston/tinyopds
 *
 * Copyright (c) 2013-2025 SeNSSoFT
 * SPDX-License-Identifier: MIT
 *
 * This module handles XSL transformations for converting
 * OPDS XML feeds to HTML for web browsers
 * 
 */

using System;
using System.IO;
using System.Reflection;
using System.Xml;
using System.Xml.Xsl;
using System.Xml.XPath;
using TinyOPDS.Data;

namespace TinyOPDS.Server
{
    /// <summary>
    /// Handles XSL transformations for OPDS to HTML conversion
    /// </summary>
    public class XslTransformHandler
    {
        private readonly XslCompiledTransform xslTransform = new XslCompiledTransform();
        private readonly object xslLock = new object();
        private readonly object argsCacheLock = new object();
        private XsltArgumentList cachedArgs;
        private int cachedBooksCount = -1;
        private string cachedLanguage;
        private string cachedServerName;
        private bool cachedDarkTheme;

        public XslTransformHandler()
        {
            InitializeXslTransform();
        }

        /// <summary>
        /// Initializes XSL transform from file or embedded resource
        /// </summary>
        private void InitializeXslTransform()
        {
            try
            {
                string xslFileName = Path.Combine(Utils.ServiceFilesLocation, "xml2html.xsl");

                if (File.Exists(xslFileName))
                {
                    xslTransform.Load(xslFileName);
                    Log.WriteLine(LogLevel.Info, "Loaded external XSL template: {0}", xslFileName);
                }
                else
                {
                    using (Stream resStream = Assembly.GetExecutingAssembly().GetManifestResourceStream(
                        Utils.ResourceRoot + ".Resources.xml2html.xsl"))
                    {
                        if (resStream != null)
                        {
                            using (XmlReader reader = XmlReader.Create(resStream))
                                xslTransform.Load(reader);
                            Log.WriteLine(LogLevel.Info, "Loaded embedded XSL template");
                        }
                        else
                        {
                            Log.WriteLine(LogLevel.Warning, "XSL template not found");
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Log.WriteLine(LogLevel.Error, "Error loading XSL template: {0}", ex.Message);
            }
        }

        /// <summary>
        /// Reloads XSL transform (useful for development)
        /// </summary>
        public void ReloadTransform()
        {
            InitializeXslTransform();
        }

        /// <summary>
        /// Transforms OPDS XML to HTML using XSL template (lock-free in Release, UTF-8)
        /// </summary>
        public string TransformToHtml(string xml)
        {
            try
            {
#if DEBUG
                lock (xslLock)
                {
                    InitializeXslTransform();
                }
#endif
                using (var stringReader = new StringReader(xml))
                using (var stringWriter = new Utf8StringWriter())
                {
                    var xPathDoc = new XPathDocument(stringReader);
                    XsltArgumentList args = GetOrCreateXsltArguments();
                    xslTransform.Transform(xPathDoc, args, stringWriter);
                    return stringWriter.ToString();
                }
            }
            catch (Exception ex)
            {
                Log.WriteLine(LogLevel.Error, "XSL transformation error: {0}", ex.Message);
                return null;
            }
        }

        private XsltArgumentList GetOrCreateXsltArguments()
        {
            int booksCount = Library.Count;
            string language = Localizer.Language;
            string serverName = Properties.Settings.Default.ServerName;
            bool darkTheme = Properties.Settings.Default.DarkThemeOnWeb;

            lock (argsCacheLock)
            {
                if (cachedArgs != null &&
                    cachedBooksCount == booksCount &&
                    cachedLanguage == language &&
                    cachedServerName == serverName &&
                    cachedDarkTheme == darkTheme)
                {
                    return cachedArgs;
                }

                cachedArgs = CreateXsltArguments(booksCount, serverName, darkTheme);
                cachedBooksCount = booksCount;
                cachedLanguage = language;
                cachedServerName = serverName;
                cachedDarkTheme = darkTheme;
                return cachedArgs;
            }
        }

        /// <summary>
        /// Creates XSLT argument list with all necessary parameters
        /// </summary>
        private XsltArgumentList CreateXsltArguments(int booksCount, string serverName, bool darkTheme)
        {
            XsltArgumentList args = new XsltArgumentList();

            // Server and library information
            args.AddParam("serverVersion", "", Utils.ServerVersionName.Replace("running on ", ""));

            // Library name with book count and proper plural form
            var books = StringUtils.ApplyPluralForm(booksCount, Localizer.Language, string.Format(Localizer.Text("{0} books"), booksCount));
            string libName = string.Format("{0}: {1}", serverName, books);
            args.AddParam("libName", "", libName);
            if (darkTheme)
            {
                args.AddParam("darkTheme", "", "dark");
            }

            // Web interface localization
            AddWebInterfaceParameters(args);

            // Reader localization
            AddReaderParameters(args);

            return args;
        }

        /// <summary>
        /// Adds web interface localization parameters
        /// </summary>
        private void AddWebInterfaceParameters(XsltArgumentList args)
        {
            args.AddParam("uiLanguage", "", Localizer.Language);
            args.AddParam("searchPlaceholder", "", Localizer.Text("Search authors or books..."));
            args.AddParam("searchButtonText", "", Localizer.Text("Search"));
            args.AddParam("formatText", "", Localizer.Text("Format:"));
            args.AddParam("sizeText", "", Localizer.Text("Size:"));
            args.AddParam("downloadText", "", Localizer.Text("Download"));
            args.AddParam("downloadEpubText", "", Localizer.Text("Download EPUB"));
            args.AddParam("readText", "", Localizer.Text("Read"));
        }

        /// <summary>
        /// Adds reader localization parameters
        /// </summary>
        private void AddReaderParameters(XsltArgumentList args)
        {
            args.AddParam("readerTableOfContents", "", Localizer.Text("Table of Contents"));
            args.AddParam("readerOpenBook", "", Localizer.Text("Open Book"));
            args.AddParam("readerDecreaseFont", "", Localizer.Text("Decrease Font"));
            args.AddParam("readerIncreaseFont", "", Localizer.Text("Increase Font"));
            args.AddParam("readerChangeFont", "", Localizer.Text("Change Font"));
            args.AddParam("readerChangeTheme", "", Localizer.Text("Change Theme"));
            args.AddParam("readerDecreaseMargins", "", Localizer.Text("Decrease Margins"));
            args.AddParam("readerIncreaseMargins", "", Localizer.Text("Increase Margins"));
            args.AddParam("readerStandardWidth", "", Localizer.Text("Standard Width"));
            args.AddParam("readerFullWidth", "", Localizer.Text("Full Width"));
            args.AddParam("readerFullscreen", "", Localizer.Text("Fullscreen"));
            args.AddParam("readerLoading", "", Localizer.Text("Loading..."));
            args.AddParam("readerErrorLoading", "", Localizer.Text("Error loading file"));
            args.AddParam("readerNoTitle", "", Localizer.Text("Untitled"));
            args.AddParam("readerUnknownAuthor", "", Localizer.Text("Unknown Author"));
            args.AddParam("readerNoChapters", "", Localizer.Text("No chapters available"));
        }

        private sealed class Utf8StringWriter : StringWriter
        {
            public override System.Text.Encoding Encoding => System.Text.Encoding.UTF8;
        }
    }
}