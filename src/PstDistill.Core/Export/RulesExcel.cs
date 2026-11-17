using ClosedXML.Excel;
using PstDistill.Core.Domain;

namespace PstDistill.Core.Export;

/// <summary>Excel template import/export for the classification rule tables.</summary>
public static class RulesExcel
{
    public static void Export(RuleSet rules, string path)
    {
        using var wb = new XLWorkbook();
        Sheet(wb, "InternalDomains", ["Domain"], rules.InternalDomains.Select(r => new object?[] { r.Domain }));
        Sheet(wb, "ClientDomains", ["Domain", "ClientName"], rules.ClientDomains.Select(r => new object?[] { r.Domain, r.ClientName }));
        Sheet(wb, "ProjectRules", ["ProjectName", "Pattern", "IsRegex", "ClientName"],
            rules.Projects.Select(r => new object?[] { r.ProjectName, r.Pattern, r.IsRegex, r.ClientName }));
        Sheet(wb, "InternalTopics", ["Topic", "Keywords", "FolderKeywords"],
            rules.InternalTopics.Select(r => new object?[] { r.Topic, r.Keywords, r.FolderKeywords }));
        Sheet(wb, "Neutral", ["Pattern", "Note"], rules.Neutral.Select(r => new object?[] { r.Pattern, r.Note }));
        var help = wb.Worksheets.Add("HuongDan");
        help.Cell(1, 1).Value = "Hướng dẫn / Instructions";
        help.Cell(2, 1).Value = "InternalDomains: tên miền nội bộ (vd: congty.com). ClientDomains: tên miền khách hàng → tên khách hàng.";
        help.Cell(3, 1).Value = "ProjectRules: Pattern là danh sách từ khóa cách nhau bởi dấu phẩy/chấm phẩy, hoặc regex nếu IsRegex = TRUE. ClientName (tùy chọn) giới hạn dự án cho một khách hàng.";
        help.Cell(4, 1).Value = "InternalTopics: Keywords khớp tiêu đề/nội dung; FolderKeywords khớp đường dẫn thư mục Outlook.";
        help.Cell(5, 1).Value = "ClientDomains/Neutral: có thể nhập tên miền (abc.com.vn) hoặc địa chỉ cụ thể (ketoan.abc@gmail.com). Neutral = bên thứ ba (kiểm toán, nhà cung cấp, máy scan…) không tính khi xét luồng nội bộ.";
        help.Column(1).Width = 140;
        wb.SaveAs(path);
    }

    public static RuleSet Import(string path)
    {
        using var wb = new XLWorkbook(path);
        return new RuleSet
        {
            InternalDomains = Rows(wb, "InternalDomains").Select(r => new InternalDomainRule { Domain = r[0] }).Where(r => r.Domain.Length > 0).ToList(),
            ClientDomains = Rows(wb, "ClientDomains").Select(r => new ClientDomainRule { Domain = r[0], ClientName = r[1] })
                .Where(r => r.Domain.Length > 0 && r.ClientName.Length > 0).ToList(),
            Projects = Rows(wb, "ProjectRules").Select(r => new ProjectRule
            {
                ProjectName = r[0], Pattern = r[1],
                IsRegex = r[2].Equals("true", StringComparison.OrdinalIgnoreCase) || r[2] == "1" || r[2].Equals("x", StringComparison.OrdinalIgnoreCase),
                ClientName = r[3].Length > 0 ? r[3] : null,
            }).Where(r => r.ProjectName.Length > 0 && r.Pattern.Length > 0).ToList(),
            InternalTopics = Rows(wb, "InternalTopics").Select(r => new InternalTopicRule { Topic = r[0], Keywords = r[1], FolderKeywords = r[2] })
                .Where(r => r.Topic.Length > 0).ToList(),
            Neutral = Rows(wb, "Neutral").Select(r => new NeutralParticipantRule { Pattern = r[0], Note = r[1].Length > 0 ? r[1] : null })
                .Where(r => r.Pattern.Length > 0).ToList(),
        };
    }

    private static void Sheet(XLWorkbook wb, string name, string[] headers, IEnumerable<object?[]> rows)
    {
        var ws = wb.Worksheets.Add(name);
        for (int i = 0; i < headers.Length; i++) ws.Cell(1, i + 1).Value = headers[i];
        ws.Row(1).Style.Font.Bold = true;
        int r = 2;
        foreach (var row in rows)
        {
            for (int i = 0; i < row.Length; i++) ws.Cell(r, i + 1).Value = XLCellValue.FromObject(row[i]);
            r++;
        }
        ws.Columns(1, headers.Length).Width = 35;
    }

    private static IEnumerable<string[]> Rows(XLWorkbook wb, string name)
    {
        if (!wb.TryGetWorksheet(name, out var ws)) yield break;
        var last = ws.LastRowUsed()?.RowNumber() ?? 1;
        for (int r = 2; r <= last; r++)
            yield return Enumerable.Range(1, 4).Select(c => ws.Cell(r, c).GetString().Trim()).ToArray();
    }
}
