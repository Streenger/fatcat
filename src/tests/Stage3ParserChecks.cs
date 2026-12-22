using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;

// Run against built TinyOPDS.exe or TinyOPDSCLI.exe: Stage3ParserChecks.exe <path-to-exe>
internal static class Stage3ParserChecks
{
    private sealed class NonSeekableCountingStream : Stream
    {
        private readonly MemoryStream inner;
        public long BytesRead { get; private set; }

        public NonSeekableCountingStream(byte[] data)
        {
            inner = new MemoryStream(data, false);
        }

        public override bool CanRead { get { return true; } }
        public override bool CanSeek { get { return false; } }
        public override bool CanWrite { get { return false; } }
        public override long Length { get { throw new NotSupportedException(); } }
        public override long Position
        {
            get { throw new NotSupportedException(); }
            set { throw new NotSupportedException(); }
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            int n = inner.Read(buffer, offset, count);
            BytesRead += n;
            return n;
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) { throw new NotSupportedException(); }
        public override void SetLength(long value) { throw new NotSupportedException(); }
        public override void Write(byte[] buffer, int offset, int count) { throw new NotSupportedException(); }

        protected override void Dispose(bool disposing)
        {
            if (disposing) inner.Dispose();
            base.Dispose(disposing);
        }
    }

    private static Assembly app;
    private static int failures;

    private static void Check(string name, Action test)
    {
        try
        {
            test();
            Console.WriteLine("PASS " + name);
        }
        catch (Exception ex)
        {
            failures++;
            Console.WriteLine("FAIL " + name + ": " + ex.GetBaseException().Message);
        }
    }

    private static void AssertTrue(bool cond, string msg)
    {
        if (!cond) throw new Exception(msg);
    }

    private static void AssertEqual(object expected, object actual, string label)
    {
        if (!object.Equals(expected, actual))
            throw new Exception(label + ": expected [" + expected + "], got [" + actual + "]");
    }

    private static object ParseFb2(Stream s, string name)
    {
        Type parserType = app.GetType("TinyOPDS.Parsers.FB2Parser", true);
        object parser = Activator.CreateInstance(parserType);
        MethodInfo m = parserType.GetMethod("Parse", new[] { typeof(Stream), typeof(string) });
        return m.Invoke(parser, new object[] { s, name });
    }

    private static string GetStringProp(object obj, string name)
    {
        return (string)obj.GetType().GetProperty(name).GetValue(obj, null);
    }

    private static IList<string> GetListProp(object obj, string name)
    {
        return (IList<string>)obj.GetType().GetProperty(name).GetValue(obj, null);
    }

    public static int Main(string[] args)
    {
        if (args.Length == 0)
        {
            Console.Error.WriteLine("Usage: Stage3ParserChecks.exe <path-to-TinyOPDS-exe>");
            return 2;
        }

        app = Assembly.LoadFrom(Path.GetFullPath(args[0]));

        Check("Lazy prefix streaming stops before large body", () =>
        {
            string head =
                "<?xml version=\"1.0\" encoding=\"utf-8\"?>" +
                "<FictionBook xmlns=\"http://www.gribuser.ru/xml/fictionbook/2.0\">" +
                "<description><title-info>" +
                "<genre>sf</genre>" +
                "<author><first-name>Ivan</first-name><last-name>Petrov</last-name></author>" +
                "<book-title>Star Voyage</book-title>" +
                "<sequence name=\"Galactic\" number=\"3\"/>" +
                "</title-info><document-info><id>11111111-2222-3333-4444-555555555555</id></document-info></description>" +
                "<body><section><p>";
            string tail = new string('A', 256 * 1024) + "</p></section></body></FictionBook>";
            byte[] data = Encoding.UTF8.GetBytes(head + tail);

            using (var s = new NonSeekableCountingStream(data))
            {
                object book = ParseFb2(s, "test.fb2");
                AssertEqual("Star Voyage", GetStringProp(book, "Title"), "Title");
                var authors = GetListProp(book, "Authors");
                AssertTrue(authors.Count == 1 && authors[0] == "Petrov Ivan", "Author mismatch");
                AssertTrue(s.BytesRead < 32768, "Expected early stop < 32 KB, read " + s.BytesRead);
            }
        });

        Check("Sanitizer fallback works on non-seekable stream with ns0 prefix", () =>
        {
            string xml =
                "<?xml version=\"1.0\" encoding=\"utf-8\"?>" +
                "<ns0:FictionBook xmlns:ns0=\"http://www.gribuser.ru/xml/fictionbook/2.0\">" +
                "<ns0:description><ns0:title-info>" +
                "<ns0:genre>prose</ns0:genre>" +
                "<ns0:author><ns0:first-name>Anna</ns0:first-name><ns0:last-name>Sidorova</ns0:last-name></ns0:author>" +
                "<ns0:book-title>Sanitized Title</ns0:book-title>" +
                "</ns0:title-info><ns0:document-info><ns0:id>22222222-2222-3333-4444-555555555555</ns0:id></ns0:document-info></ns0:description>" +
                "<ns0:body><ns0:section><ns0:p>Text</ns0:p></ns0:section></ns0:body></ns0:FictionBook>";
            byte[] data = Encoding.UTF8.GetBytes(xml);

            using (var s = new NonSeekableCountingStream(data))
            {
                object book = ParseFb2(s, "ns0.fb2");
                AssertEqual("Sanitized Title", GetStringProp(book, "Title"), "Title");
                var authors = GetListProp(book, "Authors");
                AssertTrue(authors.Count == 1 && authors[0] == "Sidorova Anna", "Author mismatch");
            }
        });

        Check("Body author fallback reads full non-seekable stream when author missing", () =>
        {
            string xml =
                "<?xml version=\"1.0\" encoding=\"utf-8\"?>" +
                "<FictionBook xmlns=\"http://www.gribuser.ru/xml/fictionbook/2.0\">" +
                "<description><title-info>" +
                "<genre>sf</genre>" +
                "<book-title>Hidden Author Book</book-title>" +
                "</title-info><document-info><id>33333333-2222-3333-4444-555555555555</id></document-info></description>" +
                "<!-- " + new string('x', 40000) + " -->" +
                "<body><title><p>Body Writer</p><p>Hidden Author Book</p></title><section><p>Text</p></section></body></FictionBook>";
            byte[] data = Encoding.UTF8.GetBytes(xml);

            using (var s = new NonSeekableCountingStream(data))
            {
                object book = ParseFb2(s, "body_author.fb2");
                AssertEqual("Hidden Author Book", GetStringProp(book, "Title"), "Title");
                var authors = GetListProp(book, "Authors");
                AssertTrue(authors.Count == 1 && authors[0] == "Writer Body", "Expected Writer Body, got " + (authors.Count > 0 ? authors[0] : "<empty>"));
            }
        });

        Check("Numeric entities keep XML-reserved <, >, & valid", () =>
        {
            string xml =
                "<?xml version=\"1.0\" encoding=\"utf-8\"?>" +
                "<FictionBook xmlns=\"http://www.gribuser.ru/xml/fictionbook/2.0\">" +
                "<description><title-info>" +
                "<genre>sf</genre>" +
                "<author><first-name>Test</first-name><last-name>User</last-name></author>" +
                "<book-title>&#1041; &#60;A&#62; &#38; B</book-title>" +
                "</title-info><document-info><id>44444444-2222-3333-4444-555555555555</id></document-info></description>" +
                "<body><section><p>Text</p></section></body></FictionBook>";
            byte[] data = Encoding.UTF8.GetBytes(xml);

            using (var s = new NonSeekableCountingStream(data))
            {
                object book = ParseFb2(s, "entities.fb2");
                AssertEqual("Б <A> & B", GetStringProp(book, "Title"), "Title");
            }
        });

        Console.WriteLine("Failures: " + failures);
        return failures == 0 ? 0 : 1;
    }
}
