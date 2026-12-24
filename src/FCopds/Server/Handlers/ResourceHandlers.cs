/*
 * This file is part of TinyOPDS server project
 * https://github.com/sensboston/tinyopds
 *
 * Copyright (c) 2013-2025 SeNSSoFT
 * SPDX-License-Identifier: MIT
 *
 * This module handles static resources like icons, logos,
 * and OpenSearch descriptors
 * 
 */

using System;
using System.IO;
using System.Reflection;
using TinyOPDS.OPDS;

namespace TinyOPDS.Server
{
    /// <summary>
    /// Handles static resource requests
    /// </summary>
    public class ResourceHandlers
    {
        /// <summary>
        /// Handles icon file requests
        /// </summary>
        public void HandleIconRequest(HttpProcessor processor, string request)
        {
            try
            {
                string iconName = Path.GetFileName(request);
                string resourceName = Utils.ResourceRoot + ".Resources." + iconName;

                using (Stream stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(resourceName))
                {
                    if (stream != null && stream.Length > 0)
                    {
                        processor.WriteSuccess("image/x-icon");
                        stream.CopyTo(processor.OutputStream.BaseStream);
                        processor.OutputStream.BaseStream.Flush();
                        return;
                    }
                }

                Log.WriteLine(LogLevel.Warning, "Icon not found: {0}", iconName);
                processor.WriteFailure();
            }
            catch (Exception ex)
            {
                Log.WriteLine(LogLevel.Error, "Icon request error: {0}", ex.Message);
                processor.WriteFailure();
            }
        }

        /// <summary>
        /// Handles logo.png request
        /// </summary>
        public void HandleDummyCoverRequest(HttpProcessor processor, string imageName)
        {
            try
            {
                string resourceName = Utils.ResourceRoot + $".Resources.{imageName}";

                using (Stream stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(resourceName))
                {
                    if (stream != null && stream.Length > 0)
                    {
                        processor.WriteSuccess(imageName.Contains("png") ? "image/png" : "image/jpeg");
                        stream.CopyTo(processor.OutputStream.BaseStream);
                        processor.OutputStream.BaseStream.Flush();
                        return;
                    }
                }

                Log.WriteLine(LogLevel.Warning, "Image not found in resources");
                processor.WriteFailure();
            }
            catch (Exception ex)
            {
                Log.WriteLine(LogLevel.Error, "Image request error: {0}", ex.Message);
                processor.WriteFailure();
            }
        }

        /// <summary>
        /// Handles OpenSearch description document request
        /// </summary>
        public void HandleOpenSearchRequest(HttpProcessor processor, bool isOPDSRequest)
        {
            try
            {
                string xml = new OpenSearch().OpenSearchDescription().ToStringWithDeclaration();
                xml = xml.Insert(xml.IndexOf("<OpenSearchDescription") + 22,
                    " xmlns=\"http://a9.com/-/spec/opensearch/1.1/\"");

                // OpenSearch always needs to be accessible from root
                xml = OPDSUtilities.ApplyUriPrefixes(xml, false);

                processor.WriteSuccess("application/atom+xml;charset=utf-8");
                processor.OutputStream.Write(xml);
            }
            catch (Exception ex)
            {
                Log.WriteLine(LogLevel.Error, "OpenSearch request error: {0}", ex.Message);
                processor.WriteFailure();
            }
        }

        /// <summary>
        /// Handles JavaScript file requests from embedded resources
        /// </summary>
        public void HandleJavaScriptRequest(HttpProcessor processor, string request)
        {
            try
            {
                // Extract script name from request
                string scriptName = Path.GetFileName(request);
                if (string.IsNullOrEmpty(scriptName))
                {
                    processor.WriteFailure();
                    return;
                }

                // Build resource name
                string resourceName = Utils.ResourceRoot + ".Resources." + scriptName;

                // Try to load from embedded resources
                using (Stream stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(resourceName))
                {
                    if (stream != null && stream.Length > 0)
                    {
                        processor.WriteSuccess("application/javascript");
                        stream.CopyTo(processor.OutputStream.BaseStream);
                        processor.OutputStream.BaseStream.Flush();
                        Log.WriteLine(LogLevel.Info, "Served JavaScript file: {0}", scriptName);
                        return;
                    }
                }

                Log.WriteLine(LogLevel.Warning, "JavaScript file not found in resources: {0}", scriptName);
                processor.WriteFailure();
            }
            catch (Exception ex)
            {
                Log.WriteLine(LogLevel.Error, "JavaScript request error for {0}: {1}", request, ex.Message);
                processor.WriteFailure();
            }
        }

        public void HandleWebResource(HttpProcessor processor, string fileName, string contentType)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(fileName) || fileName.Contains("..") || fileName.Contains("/") || fileName.Contains("\\"))
                {
                    processor.WriteFailure();
                    return;
                }
                var asm = Assembly.GetExecutingAssembly();
                string prefix = Utils.ResourceRoot + ".Resources.";
                Stream stream = asm.GetManifestResourceStream(prefix + "web." + fileName)
                    ?? asm.GetManifestResourceStream(prefix + fileName);

                using (stream)
                {
                    if (stream != null && stream.Length > 0)
                    {
                        processor.WriteSuccess(contentType);
                        stream.CopyTo(processor.OutputStream.BaseStream);
                        processor.OutputStream.BaseStream.Flush();
                        return;
                    }
                }
                processor.WriteFailure();
            }
            catch (Exception ex)
            {
                Log.WriteLine(LogLevel.Error, "Web resource error for {0}: {1}", fileName, ex.Message);
                processor.WriteFailure();
            }
        }

        public const int SitemapBooksPerPage = 10000;

        private const string RobotsTxtTemplate =
@"# Google
User-agent: Googlebot
User-agent: Googlebot-Image
User-agent: Googlebot-Video
User-agent: Googlebot-News
User-agent: Google-InspectionTool
User-agent: GoogleOther
User-agent: GoogleOther-Image
User-agent: GoogleOther-Video
User-agent: Google-CloudVertexBot
User-agent: Google-Extended
User-agent: AdsBot-Google
User-agent: AdsBot-Google-Mobile
User-agent: Mediapartners-Google
User-agent: Storebot-Google
# Meta
User-agent: facebookexternalhit
User-agent: meta-webindexer
User-agent: meta-externalads
User-agent: meta-externalagent
User-agent: meta-externalfetcher
# Amazon Web Search
User-agent: Amazonbot
User-agent: Amzn-SearchBot
User-agent: Amzn-User
# Yandex
User-agent: Yandex
User-agent: YandexBot
Allow: /

# All other crawlers
User-agent: *
Disallow: /

Sitemap: {0}/sitemap.xml
";

        private static string GetBaseUrl(HttpProcessor p)
        {
            bool secure = p.IsHttps || (p.HttpHeaders.ContainsKey("X-Forwarded-Proto") &&
                string.Equals(p.HttpHeaders["X-Forwarded-Proto"], "https", StringComparison.OrdinalIgnoreCase));
            string host = p.HttpHeaders.ContainsKey("Host") && !string.IsNullOrWhiteSpace(p.HttpHeaders["Host"])
                ? p.HttpHeaders["Host"].Trim()
                : "localhost";
            return (secure ? "https://" : "http://") + host;
        }

        private static string XmlEscape(string s)
        {
            if (string.IsNullOrEmpty(s)) return string.Empty;
            return System.Security.SecurityElement.Escape(s);
        }

        public void HandleRobotsTxt(HttpProcessor processor)
        {
            string body = string.Format(RobotsTxtTemplate, GetBaseUrl(processor));
            processor.WriteCustomResponse("200 OK", "text/plain; charset=utf-8", body, "Cache-Control: public, max-age=3600");
        }

        public void HandleSitemapIndex(HttpProcessor processor)
        {
            string baseUrl = GetBaseUrl(processor);
            int totalBooks = Math.Max(0, Data.Library.Count);
            int pages = totalBooks > 0 ? ((totalBooks + SitemapBooksPerPage - 1) / SitemapBooksPerPage) : 0;
            string today = DateTime.UtcNow.ToString("yyyy-MM-dd");

            var sb = new System.Text.StringBuilder(4096);
            sb.Append("<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n");
            sb.Append("<sitemapindex xmlns=\"http://www.sitemaps.org/schemas/sitemap/0.9\">\n");
            sb.Append("  <sitemap><loc>").Append(XmlEscape(baseUrl)).Append("/sitemap-core.xml</loc><lastmod>").Append(today).Append("</lastmod></sitemap>\n");
            for (int i = 1; i <= pages; i++)
            {
                sb.Append("  <sitemap><loc>").Append(XmlEscape(baseUrl)).Append("/sitemap-books-").Append(i).Append(".xml</loc></sitemap>\n");
            }
            sb.Append("</sitemapindex>\n");

            processor.WriteCustomResponse("200 OK", "application/xml; charset=utf-8", sb.ToString(), "Cache-Control: public, max-age=3600");
        }

        public void HandleSitemapCore(HttpProcessor processor)
        {
            string baseUrl = GetBaseUrl(processor);
            string today = DateTime.UtcNow.ToString("yyyy-MM-dd");
            string[] paths = { "/", "/opds", "/opds/authors", "/opds/sequences", "/opds/genres", "/opds/new" };

            var sb = new System.Text.StringBuilder(1024);
            sb.Append("<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n");
            sb.Append("<urlset xmlns=\"http://www.sitemaps.org/schemas/sitemap/0.9\">\n");
            for (int i = 0; i < paths.Length; i++)
            {
                string prio = i == 0 ? "1.0" : (i == 1 ? "0.9" : "0.7");
                sb.Append("  <url><loc>").Append(XmlEscape(baseUrl + paths[i])).Append("</loc><lastmod>").Append(today).Append("</lastmod><changefreq>daily</changefreq><priority>").Append(prio).Append("</priority></url>\n");
            }
            sb.Append("</urlset>\n");

            processor.WriteCustomResponse("200 OK", "application/xml; charset=utf-8", sb.ToString(), "Cache-Control: public, max-age=3600");
        }

        public void HandleSitemapBooks(HttpProcessor processor, int page)
        {
            if (page < 1)
            {
                processor.WriteCustomResponse("404 Not Found", "text/plain; charset=utf-8", "Not Found");
                return;
            }

            string baseUrl = GetBaseUrl(processor);
            int offset = (page - 1) * SitemapBooksPerPage;
            var entries = Data.Library.GetSitemapBookEntries(offset, SitemapBooksPerPage);
            if (entries == null || entries.Count == 0)
            {
                processor.WriteCustomResponse("404 Not Found", "text/plain; charset=utf-8", "Not Found");
                return;
            }

            var sb = new System.Text.StringBuilder(entries.Count * 140 + 256);
            sb.Append("<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n");
            sb.Append("<urlset xmlns=\"http://www.sitemaps.org/schemas/sitemap/0.9\">\n");
            foreach (var e in entries)
            {
                sb.Append("  <url><loc>").Append(XmlEscape(baseUrl + "/reader/" + Uri.EscapeDataString(e.Id))).Append("</loc>");
                if (e.AddedTicks > 0)
                {
                    try
                    {
                        string dt = new DateTime(e.AddedTicks, DateTimeKind.Utc).ToString("yyyy-MM-dd");
                        sb.Append("<lastmod>").Append(dt).Append("</lastmod>");
                    }
                    catch { }
                }
                sb.Append("</url>\n");
            }
            sb.Append("</urlset>\n");

            processor.WriteCustomResponse("200 OK", "application/xml; charset=utf-8", sb.ToString(), "Cache-Control: public, max-age=21600");
        }
    }
}