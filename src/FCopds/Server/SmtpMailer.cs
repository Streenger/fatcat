/*
 * This file is part of FatCatOPDS server project (based on TinyOPDS)
 * Copyright (c) 2026 Rid Streenger (rid@streenger.net)
 * SPDX-License-Identifier: MIT
 */

using System;
using System.Net;
using System.Net.Mail;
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
                string from = cfg.GetEffectiveFrom();
                using (var message = new MailMessage())
                {
                    message.From = new MailAddress(from, "FatCatOPDS");
                    message.To.Add(new MailAddress(toEmail.Trim()));
                    message.Subject = subject ?? "FatCatOPDS";
                    message.SubjectEncoding = Encoding.UTF8;
                    message.Body = bodyText ?? string.Empty;
                    message.BodyEncoding = Encoding.UTF8;
                    message.IsBodyHtml = false;

                    using (var client = new SmtpClient(cfg.Host.Trim(), cfg.Port))
                    {
                        client.EnableSsl = cfg.UseSsl;
                        client.Timeout = 15000;
                        client.DeliveryMethod = SmtpDeliveryMethod.Network;

                        if (!string.IsNullOrWhiteSpace(cfg.Username))
                        {
                            client.UseDefaultCredentials = false;
                            client.Credentials = new NetworkCredential(cfg.Username.Trim(), cfg.Password ?? string.Empty);
                        }

                        client.Send(message);
                    }
                }

                Log.WriteLine(LogLevel.Info, "SMTP email sent to {0}: {1}", toEmail, subject);
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                Log.WriteLine(LogLevel.Warning, "SMTP send failed to {0}: {1}", toEmail, ex.Message);
                return false;
            }
        }
    }
}
