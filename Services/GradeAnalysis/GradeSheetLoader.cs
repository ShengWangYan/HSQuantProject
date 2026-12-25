using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace HensieyeQuant.Services.GradeAnalysis;

/// <summary>把成绩单文件读成二维网格（xlsx / csv / txt）。</summary>
public static class GradeSheetLoader
{
    public static List<List<string>> LoadGrid(byte[] data, string fileName)
    {
        if (data is null || data.Length == 0) return [];

        var kind = DocumentReader.Detect(data, fileName);
        if (kind == DocumentReader.Kind.Xlsx)
            return XlsxReader.ReadFirstSheet(data);

        return ParseDelimited(DecodeText(data));
    }

    private static string DecodeText(byte[] data)
    {
        try
        {
            if (data.Length >= 3 && data[0] == 0xEF && data[1] == 0xBB && data[2] == 0xBF)
                return Encoding.UTF8.GetString(data, 3, data.Length - 3);
            return Encoding.UTF8.GetString(data);
        }
        catch
        {
            try { return Encoding.Default.GetString(data); }
            catch { return ""; }
        }
    }

    private static List<List<string>> ParseDelimited(string text)
    {
        var rows = new List<List<string>>();
        if (string.IsNullOrWhiteSpace(text)) return rows;

        using var reader = new StringReader(text);
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            line = line.TrimEnd('\r');
            if (line.Length == 0) continue;

            char sep = '\t';
            if (line.Count(c => c == ',') >= line.Count(c => c == '\t')
                && line.Count(c => c == ',') >= line.Count(c => c == ';'))
                sep = ',';
            else if (line.Count(c => c == ';') > line.Count(c => c == '\t'))
                sep = ';';

            rows.Add(SplitLine(line, sep));
        }

        return rows;
    }

    private static List<string> SplitLine(string line, char sep)
    {
        var cells = new List<string>();
        var sb = new StringBuilder();
        var inQuotes = false;

        for (var i = 0; i < line.Length; i++)
        {
            var ch = line[i];
            if (ch == '"')
            {
                if (inQuotes && i + 1 < line.Length && line[i + 1] == '"')
                {
                    sb.Append('"');
                    i++;
                }
                else inQuotes = !inQuotes;
                continue;
            }

            if (ch == sep && !inQuotes)
            {
                cells.Add(sb.ToString().Trim());
                sb.Clear();
                continue;
            }

            sb.Append(ch);
        }

        cells.Add(sb.ToString().Trim());
        return cells;
    }
}
