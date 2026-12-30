using System.IO.Compression;

namespace MQVirtualDesktop;

/// <summary>最小的无宏 Open XML 副本。Word 两份同名不同目录，Excel 只有两行一列。</summary>
static class OfficeSample
{
    public static (string File, string Args, string Hash) Create(string directory, string key, bool sheet, bool wps = false)
    {
        string app = InstalledApplications.Executable(wps ? sheet ? "et.exe" : "wps.exe" : sheet ? "excel.exe" : "winword.exe");
        string path = Path.Combine(directory, TestSamples.SampleName(SessionLink.LaunchId, sheet));
        string stamp = "MQ" + key[..7];
        using var file = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
        Write(file, stamp, sheet);
        file.Position = 0;
        string hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(file));
        string option = wps
            ? Path.GetFileName(app).Equals("wpsoffice.exe", StringComparison.OrdinalIgnoreCase)
                ? sheet ? "/prometheus /et" : "/prometheus /wps" : "/n"
            : sheet ? "/safe" : "/a";
        return (app, $"{option} \"{path}\"", hash);
    }

    internal static void Write(Stream file, string stamp, bool sheet)
    {
        using var package = new ZipArchive(file, ZipArchiveMode.Create, leaveOpen: true);
        void Part(string part, string xml)
        {
            using var writer = new StreamWriter(package.CreateEntry(part).Open());
            writer.Write(xml);
        }
        const string ns = "http://schemas.openxmlformats.org/";
        const string rel = ns + "officeDocument/2006/relationships";
        const string type = "application/vnd.openxmlformats-officedocument.";
        string main = sheet ? "xl/workbook.xml" : "word/document.xml";
        string mime = sheet ? "spreadsheetml.sheet.main+xml" : "wordprocessingml.document.main+xml";
        string extra = sheet ? $"<Override PartName=\"/xl/worksheets/sheet1.xml\" ContentType=\"{type}spreadsheetml.worksheet+xml\"/>" : "";
        Part("[Content_Types].xml", $"""
            <Types xmlns="{ns}package/2006/content-types">
              <Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/>
              <Default Extension="xml" ContentType="application/xml"/>
              <Override PartName="/{main}" ContentType="{type}{mime}"/>{extra}
            </Types>
            """);
        Part("_rels/.rels", $"""
            <Relationships xmlns="{ns}package/2006/relationships">
              <Relationship Id="rId1" Type="{rel}/officeDocument" Target="{main}"/>
            </Relationships>
            """);
        if (sheet)
        {
            const string table = ns + "spreadsheetml/2006/main";
            Part(main, $"""
                <workbook xmlns="{table}" xmlns:r="{rel}"><sheets>
                  <sheet name="Sample" sheetId="1" r:id="rId1"/>
                </sheets></workbook>
                """);
            Part("xl/_rels/workbook.xml.rels", $"""
                <Relationships xmlns="{ns}package/2006/relationships">
                  <Relationship Id="rId1" Type="{rel}/worksheet" Target="worksheets/sheet1.xml"/>
                </Relationships>
                """);
            Part("xl/worksheets/sheet1.xml", $"""
                <worksheet xmlns="{table}"><cols><col min="1" max="1" width="22" customWidth="1"/></cols><sheetData>
                  <row r="1"><c r="A1" t="inlineStr"><is><t>{stamp}</t></is></c></row>
                  <row r="2"><c r="A2" t="inlineStr"><is><t>Second</t></is></c></row>
                </sheetData></worksheet>
                """);
        }
        else Part(main, $"""
            <w:document xmlns:w="{ns}wordprocessingml/2006/main">
              <w:body><w:p><w:r><w:t>{stamp}</w:t></w:r></w:p></w:body>
            </w:document>
            """);
    }
}
