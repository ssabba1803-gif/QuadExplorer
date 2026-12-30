using QuadExplorer.Models;
using Xunit;

namespace QuadExplorer.Tests;

public class FileIconTests
{
    [Theory]
    [InlineData(".xlsx")]
    [InlineData(".XLSX")]
    [InlineData(".xls")]
    [InlineData(".xlsm")]
    [InlineData(".xlsb")]
    [InlineData(".xltx")]
    [InlineData(".xltm")]
    [InlineData(".CSV")]
    public void GetIconKind_ExcelExtensions(string extension)
    {
        Assert.Equal(FileIconKind.Excel, FileItem.GetIconKind(extension));
    }

    [Theory]
    [InlineData(".pptx")]
    [InlineData(".PPT")]
    [InlineData(".pptm")]
    [InlineData(".pps")]
    [InlineData(".ppsx")]
    [InlineData(".potx")]
    public void GetIconKind_PowerPointExtensions(string extension)
    {
        Assert.Equal(FileIconKind.PowerPoint, FileItem.GetIconKind(extension));
    }

    [Theory]
    [InlineData(".txt")]
    [InlineData(".docx")]
    [InlineData(".pdf")]
    [InlineData("")]
    [InlineData(".")]
    [InlineData(null)]
    public void GetIconKind_OtherExtensions_AreDefault(string? extension)
    {
        Assert.Equal(FileIconKind.Default, FileItem.GetIconKind(extension));
    }

    [Fact]
    public void IconKind_DependsOnItemKind()
    {
        var folder = new FileItem("excel.xlsx", "/excel.xlsx", true, null, null);
        var excel = new FileItem("report.xlsx", "/report.xlsx", false, 10, null);
        var powerpoint = new FileItem("slides.pptx", "/slides.pptx", false, 10, null);
        var text = new FileItem("note.txt", "/note.txt", false, 10, null);

        Assert.Equal(FileIconKind.Default, folder.IconKind); // 폴더 이름이 .xlsx여도 폴더 아이콘
        Assert.Equal(FileIconKind.Excel, excel.IconKind);
        Assert.Equal(FileIconKind.PowerPoint, powerpoint.IconKind);
        Assert.Equal(FileIconKind.Default, text.IconKind);
        Assert.Equal(FileIconKind.Default, FileItem.CreatePlaceholder("report.xlsx").IconKind);
    }
}
