using System.Text;
using System.Text.Json;

namespace DeepSeek_v4_for_VisualStudio.Tests.Integration;

public class ChatPersistenceServiceTests
{
    private readonly string _testSolutionPath = @"F:\TestProjects\TestSolution\Test.sln";

    [Fact]
    public void GetStoragePath_WithSolutionPath_ReturnsHashedPath()
    {
        var path = ChatPersistenceService.GetStoragePath(_testSolutionPath);

        path.Should().NotBeNullOrEmpty();
        path.Should().Contain("DeepSeekVS");
        path.Should().Contain("conversations");
        path.Should().EndWith(".json");
    }

    [Fact]
    public void GetStoragePath_NullPath_ReturnsUnsavedPath()
    {
        var path = ChatPersistenceService.GetStoragePath(null);

        path.Should().Contain("_unsaved.json");
    }

    [Fact]
    public void GetStoragePath_EmptyPath_ReturnsUnsavedPath()
    {
        var path = ChatPersistenceService.GetStoragePath("");

        path.Should().Contain("_unsaved.json");
    }

    [Fact]
    public void GetStoragePath_SameSolutionPath_ReturnsSameHash()
    {
        var path1 = ChatPersistenceService.GetStoragePath(_testSolutionPath);
        var path2 = ChatPersistenceService.GetStoragePath(_testSolutionPath);

        path1.Should().Be(path2);
    }

    [Fact]
    public void GetStoragePath_DifferentPaths_ReturnsDifferentFiles()
    {
        var path1 = ChatPersistenceService.GetStoragePath(@"C:\ProjectA\A.sln");
        var path2 = ChatPersistenceService.GetStoragePath(@"C:\ProjectB\B.sln");

        path1.Should().NotBe(path2);
    }

    [Fact]
    public void LoadSessions_NonExistentFile_ReturnsEmptyContainer()
    {
        // 使用一个不可能存在的路径
        var nonExistentPath = @"Z:\NonExistent\Project.sln";

        var container = ChatPersistenceService.LoadSessions(nonExistentPath);

        container.Should().NotBeNull();
        container.Sessions.Should().NotBeNull();
    }

    [Fact]
    public void LoadSessions_NullPath_ReturnsEmptyContainer()
    {
        var container = ChatPersistenceService.LoadSessions(null);

        container.Should().NotBeNull();
        container.Sessions.Should().NotBeNull();
        container.SolutionPath.Should().Be("(unsaved)");
    }

    [Fact]
    public void SaveAndLoad_RoundTrip_Works()
    {
        var testPath = string.Format(@"F:\TestData\RoundTrip{0}\Test.sln", Guid.NewGuid().ToString("N").Substring(0, 8));
        var original = new SessionsContainer
        {
            SolutionPath = testPath,
            Sessions = new List<ChatSession>
            {
                new()
                {
                    Id = "session-1",
                    Title = "Test Session",
                    CreatedAt = new DateTime(2026, 5, 15),
                    LastActiveAt = new DateTime(2026, 5, 15),
                    CompressedSummaries = new List<CompressedTurnSummary>
                    {
                        new()
                        {
                            FromTurn = 1,
                            ToTurn = 3,
                            Summary = "persisted-summary",
                            OriginalTokens = 100,
                            CompressedTokens = 20,
                        },
                    },
                }
            },
            ActiveSessionId = "session-1",
        };

        // Act: 保存
        ChatPersistenceService.SaveSessions(testPath, original);

        // Act: 加载
        var loaded = ChatPersistenceService.LoadSessions(testPath);

        // Assert
        loaded.Should().NotBeNull();
        loaded.Sessions.Should().HaveCount(1);
        loaded.Sessions[0].Id.Should().Be("session-1");
        loaded.Sessions[0].Title.Should().Be("Test Session");
        loaded.Sessions[0].CompressedSummaries.Should().ContainSingle();
        loaded.Sessions[0].CompressedSummaries[0].Summary.Should().Be("persisted-summary");
        loaded.ActiveSessionId.Should().Be("session-1");

        // Cleanup
        ChatPersistenceService.DeleteAllSessions(testPath);
    }

    /// <summary>
    /// 会话 JSON 必须是 UTF-8 无 BOM，并保留中文原文。
    /// 这样标准 JSON 工具可直接解析，也不会因 \uXXXX 展开显著放大文件。
    /// </summary>
    [Fact]
    public void SaveSessions_WritesUtf8WithoutBomAndKeepsChineseLiterals()
    {
        var testPath = string.Format(@"F:\TestData\JsonEncoding{0}\Test.sln", Guid.NewGuid().ToString("N").Substring(0, 8));
        var storagePath = ChatPersistenceService.GetStoragePath(testPath);
        var container = new SessionsContainer
        {
            SolutionPath = testPath,
            ActiveSessionId = "json-session",
            Sessions = new List<ChatSession>
            {
                new()
                {
                    Id = "json-session",
                    Title = "中文会话",
                    History = new SessionHistorySnapshot
                    {
                        Entries = new List<ContextEntryDto>
                        {
                            new()
                            {
                                Role = "assistant",
                                Content = "中文内容：保留 \"引号\" 与 \\ 路径。",
                            },
                        },
                    },
                },
            },
        };

        try
        {
            ChatPersistenceService.SaveSessions(testPath, container);

            byte[] bytes = File.ReadAllBytes(storagePath);
            bool hasUtf8Bom = bytes.Length >= 3
                && bytes[0] == 0xEF
                && bytes[1] == 0xBB
                && bytes[2] == 0xBF;
            hasUtf8Bom.Should().BeFalse("JSON 文件不能带 BOM");

            string json = Encoding.UTF8.GetString(bytes);
            json.Should().Contain("中文会话");
            json.Should().Contain("中文内容");
            json.Should().NotContain("\\u4E2D", "会话存储不应把中文展开成 Unicode 转义");

            using var document = JsonDocument.Parse(json);
            document.RootElement
                .GetProperty("sessions")[0]
                .GetProperty("history")
                .GetProperty("entries")[0]
                .GetProperty("content")
                .GetString()
                .Should().Be("中文内容：保留 \"引号\" 与 \\ 路径。");
        }
        finally
        {
            ChatPersistenceService.DeleteAllSessions(testPath);
        }
    }

    [Fact]
    public void SaveSessions_NullContainer_DoesNothing()
    {
        var testPath = @"F:\TestData\NullContainer\Test.sln";

        var act = () => ChatPersistenceService.SaveSessions(testPath, null!);

        act.Should().NotThrow();
    }

    [Fact]
    public void SaveSessions_NormalizesSolutionPathMetadata()
    {
        var testPath = string.Format(@"F:\TestData\PathMetadata{0}\Test.sln", Guid.NewGuid().ToString("N").Substring(0, 8));
        var container = new SessionsContainer
        {
            SolutionPath = "(unsaved)",
            Sessions = new List<ChatSession>
            {
                new() { Id = "metadata-session", Title = "Metadata" }
            }
        };

        ChatPersistenceService.SaveSessions(testPath, container);
        var loaded = ChatPersistenceService.LoadSessions(testPath);

        loaded.SolutionPath.Should().Be(testPath);
        ChatPersistenceService.DeleteAllSessions(testPath);
    }

    [Fact]
    public void SaveSessions_EmptyContainer_DoesNotOverwriteExistingHistory()
    {
        var testPath = string.Format(@"F:\TestData\EmptyGuard{0}\Test.sln", Guid.NewGuid().ToString("N").Substring(0, 8));
        var original = new SessionsContainer
        {
            SolutionPath = testPath,
            Sessions = new List<ChatSession>
            {
                new() { Id = "preserved-session", Title = "Preserved" }
            },
            ActiveSessionId = "preserved-session",
        };

        ChatPersistenceService.SaveSessions(testPath, original);
        ChatPersistenceService.SaveSessions(testPath, new SessionsContainer
        {
            SolutionPath = testPath,
            Sessions = new List<ChatSession>(),
        });

        var loaded = ChatPersistenceService.LoadSessions(testPath);
        loaded.Sessions.Should().ContainSingle()
            .Which.Id.Should().Be("preserved-session");

        ChatPersistenceService.DeleteAllSessions(testPath);
    }

    [Fact]
    public void LoadSessions_RepairsStaleSolutionPathMetadata()
    {
        var testPath = string.Format(@"F:\TestData\StaleMetadata{0}\Test.sln", Guid.NewGuid().ToString("N").Substring(0, 8));
        var storagePath = ChatPersistenceService.GetStoragePath(testPath);
        const string staleJson = """
            {
              "solutionPath": "(unsaved)",
              "lastSaved": "2026-09-12T23:56:06",
              "sessions": [],
              "activeSessionId": null
            }
            """;

        try
        {
            File.WriteAllText(storagePath, staleJson);
            var loaded = ChatPersistenceService.LoadSessions(testPath);

            loaded.SolutionPath.Should().Be(testPath);
        }
        finally
        {
            ChatPersistenceService.DeleteAllSessions(testPath);
        }
    }

    [Fact]
    public void DeleteAllSessions_RemovesFile()
    {
        var testPath = string.Format(@"F:\TestData\Delete{0}\Test.sln", Guid.NewGuid().ToString("N").Substring(0, 8));
        var container = new SessionsContainer
        {
            SolutionPath = testPath,
            Sessions = new List<ChatSession>
            {
                new() { Id = "to-delete", Title = "Will be deleted" }
            }
        };

        // 先保存
        ChatPersistenceService.SaveSessions(testPath, container);

        // 删除
        ChatPersistenceService.DeleteAllSessions(testPath);

        // 重新加载应返回空容器
        var reloaded = ChatPersistenceService.LoadSessions(testPath);
        reloaded.Sessions.Should().BeEmpty();
    }

    [Fact]
    public void SaveAndLoad_ActiveRunMarker_RoundTrips()
    {
        // 「执行中」标记必须在磁盘上存活：VS 被强杀/窗口被重建后，
        // 下一次加载靠它识别「上一轮没有收尾」，而不是把半截对话当成完整历史。
        var testPath = string.Format(@"F:\TestData\ActiveRun{0}\Test.sln", Guid.NewGuid().ToString("N").Substring(0, 8));
        var startedAt = new DateTime(2026, 10, 30, 15, 37, 4, DateTimeKind.Local);
        var original = new SessionsContainer
        {
            SolutionPath = testPath,
            Sessions = new List<ChatSession>
            {
                new()
                {
                    Id = "running-session",
                    Title = "Running",
                    ActiveRun = new SessionActiveRun
                    {
                        TurnId = "3f2a1b9c",
                        AgentType = "Edit",
                        StartedAt = startedAt,
                    },
                }
            },
            ActiveSessionId = "running-session",
        };

        try
        {
            ChatPersistenceService.SaveSessions(testPath, original);

            var loaded = ChatPersistenceService.LoadSessions(testPath);

            var session = loaded.Sessions.Should().ContainSingle().Subject;
            session.ActiveRun.Should().NotBeNull();
            session.ActiveRun!.TurnId.Should().Be("3f2a1b9c");
            session.ActiveRun.AgentType.Should().Be("Edit");
            session.ActiveRun.StartedAt.Should().Be(startedAt);
        }
        finally
        {
            ChatPersistenceService.DeleteAllSessions(testPath);
        }
    }

    [Fact]
    public void DeleteAllSessions_NonExistentFile_DoesNotThrow()
    {
        var act = () => ChatPersistenceService.DeleteAllSessions(@"Z:\Never\Existed.sln");

        act.Should().NotThrow();
    }
}
