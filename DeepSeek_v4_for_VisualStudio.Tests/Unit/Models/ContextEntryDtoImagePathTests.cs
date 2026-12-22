using System.Text.Json;
using DeepSeek_v4_for_VisualStudio.Models;
using DeepSeek_v4_for_VisualStudio.Services;
using DeepSeek_v4_for_VisualStudio.Utils;

namespace DeepSeek_v4_for_VisualStudio.Tests.Unit.Models;

/// <summary>
/// 会话快照中图片附件「只存路径、不存 base64」的编解码测试。
/// </summary>
public class ContextEntryDtoImagePathTests
{
    [Fact]
    public void FromEntry_StoresPathMarker_AndToEntry_RestoresDataUri()
    {
        string tempImage = Path.Combine(Path.GetTempPath(), $"ds-img-{Guid.NewGuid():N}.png");
        File.WriteAllBytes(tempImage, new byte[] { 1, 2, 3, 4 });
        try
        {
            var entry = new ConversationContextManager.ContextEntry
            {
                EntryId = 1,
                Role = "user",
                Content = "看图",
                MultimodalContent = new List<ChatContentPart>
                {
                    new() { Type = "text", Text = "看图" },
                    new()
                    {
                        Type = "image_url",
                        ImageUrl = new ChatImageUrl
                        {
                            Url = "data:image/png;base64,AAAAAAAA",
                            LocalPath = tempImage,
                        },
                    },
                },
            };

            var dto = ContextEntryDto.FromEntry(entry);

            // 落盘形态：url 变成路径标记；且不得改写原运行时对象（发请求还要用 data URI）
            dto.MultimodalContent![1].ImageUrl!.Url.Should().Be(LocalImageRef.EncodePathMarker(tempImage));
            entry.MultimodalContent![1].ImageUrl!.Url.Should().Be("data:image/png;base64,AAAAAAAA");

            // 序列化后的 JSON 不再包含 base64 图片数据
            string json = JsonSerializer.Serialize(dto, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
            json.Should().NotContain("base64");

            // 还原：按本地路径重新生成 data URI
            string expected = "data:image/png;base64," + Convert.ToBase64String(File.ReadAllBytes(tempImage));
            var restored = dto.ToEntry();
            restored.MultimodalContent![1].ImageUrl!.Url.Should().Be(expected);
            restored.MultimodalContent[1].ImageUrl!.LocalPath.Should().Be(tempImage);
        }
        finally
        {
            File.Delete(tempImage);
        }
    }

    [Fact]
    public void ToEntry_MissingImageFile_DegradesToTextPlaceholder()
    {
        string missing = Path.Combine(Path.GetTempPath(), $"ds-missing-{Guid.NewGuid():N}.png");
        var dto = new ContextEntryDto
        {
            Role = "user",
            Content = "看图",
            MultimodalContent = new List<ChatContentPart>
            {
                new()
                {
                    Type = "image_url",
                    ImageUrl = new ChatImageUrl { Url = LocalImageRef.EncodePathMarker(missing) },
                },
            },
        };

        var restored = dto.ToEntry();

        restored.MultimodalContent.Should().ContainSingle();
        restored.MultimodalContent![0].Type.Should().Be("text");
        restored.MultimodalContent[0].Text.Should().Contain("图片文件已不存在");
    }

    [Fact]
    public void FromEntry_KeepsLegacyDataUri_WhenNoLocalPath()
    {
        // 旧数据（或无来源路径的 PDF/PPT 页图）：没有 LocalPath，保持原 data URI 兼容
        var entry = new ConversationContextManager.ContextEntry
        {
            Role = "user",
            MultimodalContent = new List<ChatContentPart>
            {
                new() { Type = "image_url", ImageUrl = new ChatImageUrl { Url = "data:image/png;base64,AAAA" } },
            },
        };

        var dto = ContextEntryDto.FromEntry(entry);

        dto.MultimodalContent![0].ImageUrl!.Url.Should().Be("data:image/png;base64,AAAA");
        dto.ToEntry().MultimodalContent![0].ImageUrl!.Url.Should().Be("data:image/png;base64,AAAA");
    }
}
