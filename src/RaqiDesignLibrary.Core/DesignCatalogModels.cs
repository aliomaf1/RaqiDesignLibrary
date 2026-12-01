using System.Text.Json.Serialization;

namespace RaqiDesignLibrary.Core;

public sealed record DesignCategory(int Id, string Code, string Name, string EnglishName)
{
    public string DisplayName => $"{Code} · {Name}";
    public string FolderName => $"{Code} - {Name}";
    public string FormatCode(int sequence) => sequence is >= 1 and <= 9999
        ? $"{Code}{Id}{sequence:D4}" : throw new InvalidOperationException("وصل عدّاد التصنيف إلى حد التنسيق الحالي (9999).");
}

public static class DesignCategories
{
    public static IReadOnlyList<DesignCategory> All { get; } = Array.AsReadOnly<DesignCategory>([
        new(1,"Ac","مخطوطات عربية","Arabic Calligraphy"), new(2,"DL","تصاميم ليزر","Designs for Laser"),
        new(3,"BT","قوالب علب","Box Templates"), new(4,"PM","مطبوعات","Printed Materials"),
        new(5,"OF","زخارف وإطارات","Ornaments and Frames"), new(6,"AG","دروع وهدايا","Awards and Gifts"),
        new(7,"IB","مباخر","Incense Burners"), new(8,"AWB","علب أكريليك وخشب","Acrylic and Wood Boxes"),
        new(9,"WPS","لوحات حائطية واستاندات","Wall Panels and Stands"), new(10,"PF","توزيعات","Party Favors"),
        new(11,"SF","ملفات مدرسية","School Files"), new(12,"DN","أسماء مكتبية","Desk Nameplates"),
        new(13,"MG","هدايا منوعة","Miscellaneous Gifts")]);
    public static DesignCategory Get(int id) => All.FirstOrDefault(category => category.Id == id)
        ?? throw new ArgumentException("التصنيف غير معروف.");
}

public sealed class DesignAsset
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string IdentityKey { get; set; } = "";
    public string SourcePath { get; set; } = "";
    public string SourceSha256 { get; set; } = "";
    public string SourceBatchId { get; set; } = "";
    public string OriginalName { get; set; } = "";
    public List<string> SourceAliases { get; set; } = [];
    public string DesignPath { get; set; } = "";
    public string DesignSha256 { get; set; } = "";
    public string Extension { get; set; } = "";
    public string Title { get; set; } = "";
    public string Keywords { get; set; } = "";
    public int? CategoryId { get; set; }
    public int? Sequence { get; set; }
    public string? Code { get; set; }
    public List<string> PreviousCodes { get; set; } = [];
    public bool IsStandalone { get; set; }
    public bool IsExtracted { get; set; }
    public int? SourcePage { get; set; }
    public List<int> SourceShapeIds { get; set; } = [];
    public string? PreviewEntryName { get; set; }
    public string? ThumbnailPath { get; set; }
    public string? LastExportDirectory { get; set; }
    public string? LastError { get; set; }
    public DateTimeOffset CreatedUtc { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedUtc { get; set; } = DateTimeOffset.UtcNow;
    [JsonIgnore] public bool CanExport => IsStandalone && Code is not null && CategoryId is not null;
    [JsonIgnore] public DesignCategory? Category { get; set; }
}

public sealed class CatalogState
{
    public int SchemaVersion { get; set; } = 1;
    public Dictionary<int, int> Counters { get; set; } = [];
    public List<DesignCategory> Categories { get; set; } = [.. DesignCategories.All];
    public List<DesignAsset> Assets { get; set; } = [];
}

public sealed class CorelJobRequest
{
    public string Action { get; set; } = "Inspect";
    public string SourcePath { get; set; } = "";
    public string WorkDirectory { get; set; } = "";
    public string ProgId { get; set; } = "CorelDRAW.Application.27";
    public int PageNumber { get; set; } = 1;
    public List<int> ShapeIds { get; set; } = [];
    public string OutputCdrPath { get; set; } = "";
    public string OutputPngPath { get; set; } = "";
}

public sealed class CorelJobResult
{
    public bool Success { get; set; }
    public string? Error { get; set; }
    public List<CorelPageInfo> Pages { get; set; } = [];
    public string? OutputCdrPath { get; set; }
    public string? OutputPngPath { get; set; }
    public int? OwnedProcessId { get; set; }
    public string? VersionNote { get; set; }
    public string? Warning { get; set; }
}

public sealed class CorelPageInfo
{
    public int Number { get; set; }
    public string Name { get; set; } = "";
    public double Width { get; set; }
    public double Height { get; set; }
    public string? PreviewPath { get; set; }
    public List<CorelShapeInfo> Shapes { get; set; } = [];
}

public sealed class CorelShapeInfo
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public string Text { get; set; } = "";
    public string Type { get; set; } = "";
    public double Left { get; set; }
    public double Bottom { get; set; }
    public double Width { get; set; }
    public double Height { get; set; }
}
