/*
 * This file is part of FatCatOPDS server project (based on TinyOPDS)
 * Copyright (c) 2026 Rid Streenger (rid@streenger.net)
 * SPDX-License-Identifier: MIT
 */

using System;
using System.IO;
using System.Net;
using System.Net.Mail;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;

namespace TinyOPDS.Server
{
    public sealed class SmtpSettings
    {
        public string Host { get; set; }
        public int Port { get; set; } = 587;
        public bool UseSsl { get; set; } = true;
        public string Username { get; set; }
        public string Password { get; set; }
        public string FromAddress { get; set; }

        public bool IsConfigured
        {
            get
            {
                return !string.IsNullOrWhiteSpace(Host) &&
                       Port >= 1 && Port <= 65535 &&
                       !string.IsNullOrWhiteSpace(GetEffectiveFrom());
            }
        }

        public string GetEffectiveFrom()
        {
            if (!string.IsNullOrWhiteSpace(FromAddress))
                return FromAddress.Trim();
            if (!string.IsNullOrWhiteSpace(Username) && Username.Contains("@"))
                return Username.Trim();
            return string.Empty;
        }

        public static SmtpSettings FromAppSettings()
        {
            int port = Properties.Settings.Default.SmtpPort;
            if (port < 1 || port > 65535) port = 587;

            return new SmtpSettings
            {
                Host = (Properties.Settings.Default.SmtpHost ?? string.Empty).Trim(),
                Port = port,
                UseSsl = Properties.Settings.Default.SmtpUseSsl,
                Username = (Properties.Settings.Default.SmtpUser ?? string.Empty).Trim(),
                Password = CertificateStore.UnprotectString(Properties.Settings.Default.SmtpPassword),
                FromAddress = (Properties.Settings.Default.SmtpFrom ?? string.Empty).Trim()
            };
        }
    }

    public static class SmtpMailer
    {
        public static bool SendEmail(SmtpSettings cfg, string toEmail, string subject, string bodyText, out string error)
        {
            error = null;
            if (cfg == null || !cfg.IsConfigured)
            {
                error = "SMTP server is not configured.";
                return false;
            }
            if (string.IsNullOrWhiteSpace(toEmail) || !toEmail.Contains("@"))
            {
                error = "Invalid recipient email address.";
                return false;
            }

            try
            {
                EnsureTls12();
                string from = cfg.GetEffectiveFrom();
                string host = cfg.Host.Trim();
                string to = toEmail.Trim();
                string subj = subject ?? "FatCatOPDS";
                string body = bodyText ?? string.Empty;

                // System.Net.Mail.SmtpClient in .NET 4.8 does NOT support implicit SSL/TLS (port 465).
                if (cfg.UseSsl && cfg.Port == 465)
                {
                    SendImplicitSsl(cfg, host, from, to, subj, body);
                }
                else
                {
                    using (var message = new MailMessage())
                    {
                        message.From = new MailAddress(from, "FatCatOPDS");
                        message.To.Add(new MailAddress(to));
                        message.Subject = subj;
                        message.SubjectEncoding = Encoding.UTF8;
                        message.Body = body;
                        message.BodyEncoding = Encoding.UTF8;
                        message.IsBodyHtml = false;

                        using (var client = new SmtpClient(host, cfg.Port))
                        {
                            client.EnableSsl = cfg.UseSsl;
                            client.Timeout = 20000;
                            client.DeliveryMethod = SmtpDeliveryMethod.Network;

                            if (!string.IsNullOrWhiteSpace(cfg.Username))
                            {
                                client.UseDefaultCredentials = false;
                                client.Credentials = new NetworkCredential(cfg.Username.Trim(), cfg.Password ?? string.Empty);
                            }

                            client.Send(message);
                        }
                    }
                }

                Log.WriteLine(LogLevel.Info, "SMTP email sent to {0}: {1}", toEmail, subj);
                return true;
            }
            catch (Exception ex)
            {
                error = FormatSmtpError(ex);
                Log.WriteLine(LogLevel.Warning, "SMTP send failed to {0} ({1}:{2}, ssl={3}): {4}",
                    toEmail, cfg.Host, cfg.Port, cfg.UseSsl, error);
                return false;
            }
        }

        private static void EnsureTls12()
        {
            try
            {
                ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            }
            catch { }
        }

        private static string FormatSmtpError(Exception ex)
        {
            var sb = new StringBuilder();
            var smtpEx = ex as SmtpException;
            if (smtpEx != null)
                sb.Append("[").Append(smtpEx.StatusCode).Append("] ");
            sb.Append(ex.Message);
            var inner = ex.InnerException;
            int depth = 0;
            while (inner != null && depth < 3)
            {
                sb.Append(" | ").Append(inner.Message);
                inner = inner.InnerException;
                depth++;
            }
            return sb.ToString();
        }

        private static void SendImplicitSsl(SmtpSettings cfg, string host, string from, string to, string subject, string body)
        {
            using (var tcp = new TcpClient())
            {
                tcp.SendTimeout = 20000;
                tcp.ReceiveTimeout = 20000;
                var ar = tcp.BeginConnect(host, cfg.Port, null, null);
                if (!ar.AsyncWaitHandle.WaitOne(15000))
                    throw new TimeoutException("TCP connect timeout to " + host + ":" + cfg.Port);
                tcp.EndConnect(ar);

                using (var ssl = new SslStream(tcp.GetStream(), false))
                {
                    ssl.ReadTimeout = 20000;
                    ssl.WriteTimeout = 20000;
                    ssl.AuthenticateAsClient(host, null, SslProtocols.Tls12, false);

                    using (var reader = new StreamReader(ssl, Encoding.ASCII, false, 4096, true))
                    using (var writer = new StreamWriter(ssl, Encoding.ASCII, 4096, true) { NewLine = "\r\n", AutoFlush = true })
                    {
                        ExpectCode(reader, 220, "greeting");
                        SendAndExpect(writer, reader, "EHLO fatcatopds.local", 250, "EHLO");

                        if (!string.IsNullOrWhiteSpace(cfg.Username))
                        {
                            SendAndExpect(writer, reader, "AUTH LOGIN", 334, "AUTH LOGIN");
                            string userB64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(cfg.Username.Trim()));
                            SendAndExpect(writer, reader, userB64, 334, "AUTH user");
                            string passB64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(cfg.Password ?? string.Empty));
                            SendAndExpect(writer, reader, passB64, 235, "AUTH pass");
                        }

                        SendAndExpect(writer, reader, "MAIL FROM:<" + from + ">", 250, "MAIL FROM");
                        SendAndExpect(writer, reader, "RCPT TO:<" + to + ">", 250, "RCPT TO");
                        SendAndExpect(writer, reader, "DATA", 354, "DATA");

                        string subjB64 = "=?UTF-8?B?" + Convert.ToBase64String(Encoding.UTF8.GetBytes(subject)) + "?=";
                        string msg =
                            "From: FatCatOPDS <" + from + ">\r\n" +
                            "To: <" + to + ">\r\n" +
                            "Subject: " + subjB64 + "\r\n" +
                            "Date: " + DateTime.UtcNow.ToString("ddd, dd MMM yyyy HH:mm:ss +0000", System.Globalization.CultureInfo.InvariantCulture) + "\r\n" +
                            "MIME-Version: 1.0\r\n" +
                            "Content-Type: text/plain; charset=UTF-8\r\n" +
                            "Content-Transfer-Encoding: base64\r\n\r\n" +
                            Convert.ToBase64String(Encoding.UTF8.GetBytes(body), Base64FormattingOptions.InsertLineBreaks) + "\r\n.";

                        SendAndExpect(writer, reader, msg, 250, "message body");
                        try { writer.WriteLine("QUIT"); } catch { }
                    }
                }
            }
        }

        private static void SendAndExpect(StreamWriter writer, StreamReader reader, string command, int expectedCode, string step)
        {
            writer.WriteLine(command);
            ExpectCode(reader, expectedCode, step);
        }

        private static void ExpectCode(StreamReader reader, int expectedCode, string step)
        {
            string last = null;
            while (true)
            {
                string line = reader.ReadLine();
                if (line == null)
                    throw new IOException("SMTP connection closed unexpectedly during " + step);
                last = line;
                if (line.Length >= 4 && line[3] == ' ')
                    break;
            }
            int code = 0;
            if (last.Length < 3 || !int.TryParse(last.Substring(0, 3), out code) || code != expectedCode)
                throw new InvalidOperationException("SMTP " + step + " failed: " + last);
        }
    }
}
