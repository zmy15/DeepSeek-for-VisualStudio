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
        // 目录结构：存储路径是该解决方案的会话目录（以 ProjectKey 结尾，不再以 .json 结尾）
        Path.GetFileName(path).Should().StartWith("proj_");
        Path.GetFileName(path).Should().Be(StoragePaths.ProjectKey(_testSolutionPath));
    }

    [Fact]
    public void GetStoragePath_NullPath_ReturnsUnsavedPath()
    {
        var path = ChatPersistenceService.GetStoragePath(null);

        Path.GetFileName(path).Should().Be("_unsaved");
    }

    [Fact]
    public void GetStoragePath_EmptyPath_ReturnsUnsavedPath()
    {
        var path = ChatPersistenceService.GetStoragePath("");

        Path.GetFileName(path).Should().Be("_unsaved");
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
                    // 新格式：压缩摘要存进 History 快照（旧的 ChatSession.CompressedSummaries 只读不写）
                    History = new SessionHistorySnapshot
                    {
                        Entries = new List<ContextEntryDto>
                        {
                            new()
                            {
                                Role = "user",
                                Content = "hello",
                            },
                        },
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
                    },
                }
            },
            ActiveSessionId = "session-1",
        };

        try
        {
            // Act: 保存（每会话一对文件 + index.json）
            ChatPersistenceService.SaveSessions(testPath, original);

            // Act: 加载（按需加载：只读 index，得到壳会话）
            var loaded = ChatPersistenceService.LoadSessions(testPath);

            // Assert: 轻量元数据已就位，History 尚未加载
            loaded.Should().NotBeNull();
            loaded.Sessions.Should().HaveCount(1);
            loaded.Sessions[0].Id.Should().Be("session-1");
            loaded.Sessions[0].Title.Should().Be("Test Session");
            loaded.Sessions[0].History.Should().BeNull("按需加载：LoadSessions 不读取会话文件");
            loaded.ActiveSessionId.Should().Be("session-1");

            // Act: 打开该会话时才读取其文件，填充完整历史
            ChatPersistenceService.LoadSessionInto(testPath, loaded.Sessions[0]);

            loaded.Sessions[0].History.Should().NotBeNull();
            loaded.Sessions[0].History!.Entries.Should().ContainSingle();
            loaded.Sessions[0].History!.CompressedSummaries.Should().ContainSingle();
            loaded.Sessions[0].History!.CompressedSummaries[0].Summary.Should().Be("persisted-summary");

            // 旧字段只读不写：会话文件里 ChatSession 上不应再出现三个废弃字段
            string sessionJson = File.ReadAllText(SessionFile(testPath, "session-1"), Encoding.UTF8);
            using (var sessionDocument = JsonDocument.Parse(sessionJson))
            {
                var sessionElement = sessionDocument.RootElement;
                sessionElement.TryGetProperty("apiHistory", out _).Should().BeFalse();
                sessionElement.TryGetProperty("compressedSummaries", out _).Should().BeFalse();
                sessionElement.TryGetProperty("treeDataJson", out _).Should().BeFalse();

                var historyElement = sessionElement.GetProperty("history");
                historyElement.TryGetProperty("compressedSummaries", out _).Should().BeTrue();
                historyElement.TryGetProperty("treeDataJson", out _).Should().BeFalse("主文件不再写出 treeDataJson");
            }

            // index.json 也不应包含会话级废弃字段
            string indexJson = File.ReadAllText(IndexFile(testPath), Encoding.UTF8);
            indexJson.Should().NotContain("apiHistory");
            indexJson.Should().NotContain("compressedSummaries");
            indexJson.Should().NotContain("treeDataJson");
        }
        finally
        {
            CleanupAll(testPath);
        }
    }

    /// <summary>
    /// 旧字段（apiHistory / compressedSummaries / treeDataJson）只保留读取兼容：
    /// 旧单文件仍能加载并自动迁移为目录结构；旧字段可读，迁移时升级进 History 快照，
    /// 新结构文件里 ChatSession 旧字段不再写出，界面树改由独立 UI 文件承载。
    /// </summary>
    [Fact]
    public void LegacySessionFields_AreReadableButNotWrittenBack()
    {
        var testPath = string.Format(@"F:\TestData\LegacyFields{0}\Test.sln", Guid.NewGuid().ToString("N").Substring(0, 8));
        string legacyMain = LegacyMainFile(testPath);
        const string legacyJson = """
            {
              "solutionPath": "placeholder",
              "lastSaved": "2026-12-22T10:00:00",
              "activeSessionId": "legacy-session",
              "sessions": [
                {
                  "id": "legacy-session",
                  "title": "Legacy",
                  "apiHistory": [
                    { "role": "user", "content": "legacy question" }
                  ],
                  "compressedSummaries": [
                    {
                      "fromTurn": 1,
                      "toTurn": 2,
                      "summary": "legacy-summary",
                      "originalTokens": 50,
                      "compressedTokens": 10
                    }
                  ],
                  "treeDataJson": "{\"nodes\":[]}",
                  "createdAt": "2026-12-01T10:00:00",
                  "lastActiveAt": "2026-12-01T10:00:00"
                }
              ]
            }
            """;

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(legacyMain)!);
            File.WriteAllText(legacyMain, legacyJson);

            // 1) 旧单文件仍可读入：三个旧字段原样反序列化，并自动迁移到目录结构
            var loaded = ChatPersistenceService.LoadSessions(testPath);
            var session = loaded.Sessions.Should().ContainSingle().Subject;
            session.ApiHistory.Should().ContainSingle();
            session.CompressedSummaries.Should().ContainSingle();
            session.TreeDataJson.Should().Be("{\"nodes\":[]}");

            // 迁移落盘前旧字段已升级为 History 快照，旧历史不会因剥离旧字段而丢失
            session.History.Should().NotBeNull();
            session.History!.Entries.Should().ContainSingle().Which.Content.Should().Be("legacy question");
            session.History!.CompressedSummaries.Should().ContainSingle()
                .Which.Summary.Should().Be("legacy-summary");

            // 2) 新结构的会话文件：ChatSession 旧字段不再写出，History 快照正常写出
            string sessionJson = File.ReadAllText(SessionFile(testPath, "legacy-session"), Encoding.UTF8);
            using (var document = JsonDocument.Parse(sessionJson))
            {
                var sessionElement = document.RootElement;
                sessionElement.TryGetProperty("apiHistory", out _).Should().BeFalse();
                sessionElement.TryGetProperty("compressedSummaries", out _).Should().BeFalse();
                sessionElement.TryGetProperty("treeDataJson", out _).Should().BeFalse();

                var historyElement = sessionElement.GetProperty("history");
                historyElement.TryGetProperty("compressedSummaries", out _).Should().BeTrue();
                historyElement.TryGetProperty("treeDataJson", out _).Should().BeFalse("主文件不再写出 treeDataJson");
            }

            // UI 文件按会话 Id 保存界面树
            string uiPath = SessionUiFile(testPath, "legacy-session");
            File.Exists(uiPath).Should().BeTrue();
            using (var uiDocument = JsonDocument.Parse(File.ReadAllText(uiPath, Encoding.UTF8)))
            {
                uiDocument.RootElement.GetProperty("sessions")
                    .GetProperty("legacy-session")
                    .GetString()
                    .Should().Be("{\"nodes\":[]}");
            }
        }
        finally
        {
            CleanupAll(testPath);
        }
    }

    /// <summary>
    /// 落盘：会话文件（&lt;id&gt;.json）不含 treeDataJson，
    /// 界面树按会话 Id 写入 &lt;id&gt;.ui.json；重新加载并按需读取后还原。
    /// </summary>
    [Fact]
    public void SaveSessions_WritesMainWithoutTreeData_AndUiFileWithTree()
    {
        var testPath = string.Format(@"F:\TestData\UiSplit{0}\Test.sln", Guid.NewGuid().ToString("N").Substring(0, 8));
        string sessionPath = SessionFile(testPath, "split-session");
        string uiPath = SessionUiFile(testPath, "split-session");
        const string treeJson = "{\"activeLeafId\":\"n1\",\"nodes\":[{\"id\":\"n1\"}]}";
        var original = new SessionsContainer
        {
            SolutionPath = testPath,
            ActiveSessionId = "split-session",
            Sessions = new List<ChatSession>
            {
                new()
                {
                    Id = "split-session",
                    Title = "Split",
                    History = new SessionHistorySnapshot
                    {
                        Entries = new List<ContextEntryDto>
                        {
                            new() { Role = "user", Content = "你好" },
                        },
                        TreeDataJson = treeJson,
                    },
                },
            },
        };

        try
        {
            ChatPersistenceService.SaveSessions(testPath, original);

            // 会话文件：ChatSession 与 History 都不再写出 treeDataJson
            string mainJson = File.ReadAllText(sessionPath, Encoding.UTF8);
            using (var document = JsonDocument.Parse(mainJson))
            {
                var sessionElement = document.RootElement;
                sessionElement.TryGetProperty("treeDataJson", out _).Should().BeFalse();
                sessionElement.GetProperty("history").TryGetProperty("treeDataJson", out _).Should().BeFalse();
            }

            // UI 文件：按会话 Id 存放界面树
            File.Exists(uiPath).Should().BeTrue();
            string uiJson = File.ReadAllText(uiPath, Encoding.UTF8);
            using (var uiDocument = JsonDocument.Parse(uiJson))
            {
                uiDocument.RootElement.GetProperty("sessions")
                    .GetProperty("split-session")
                    .GetString()
                    .Should().Be(treeJson);
            }

            // 重新加载：LoadSessions 只给壳，按需读取后才还原界面树与历史
            var loaded = ChatPersistenceService.LoadSessions(testPath);
            var session = loaded.Sessions.Should().ContainSingle().Subject;
            session.History.Should().BeNull();

            ChatPersistenceService.LoadSessionInto(testPath, session);
            session.EffectiveTreeDataJson.Should().Be(treeJson);
            session.History!.Entries.Should().ContainSingle().Which.Content.Should().Be("你好");
        }
        finally
        {
            CleanupAll(testPath);
        }
    }

    [Fact]
    public void SaveSessions_WritesUtf8WithoutBomAndKeepsChineseLiterals()
    {
        var testPath = string.Format(@"F:\TestData\JsonEncoding{0}\Test.sln", Guid.NewGuid().ToString("N").Substring(0, 8));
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

            string sessionPath = SessionFile(testPath, "json-session");
            byte[] bytes = File.ReadAllBytes(sessionPath);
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
                .GetProperty("history")
                .GetProperty("entries")[0]
                .GetProperty("content")
                .GetString()
                .Should().Be("中文内容：保留 \"引号\" 与 \\ 路径。");
        }
        finally
        {
            CleanupAll(testPath);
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

        try
        {
            ChatPersistenceService.SaveSessions(testPath, container);
            var loaded = ChatPersistenceService.LoadSessions(testPath);

            loaded.SolutionPath.Should().Be(testPath);
        }
        finally
        {
            CleanupAll(testPath);
        }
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

        try
        {
            ChatPersistenceService.SaveSessions(testPath, original);
            ChatPersistenceService.SaveSessions(testPath, new SessionsContainer
            {
                SolutionPath = testPath,
                Sessions = new List<ChatSession>(),
            });

            var loaded = ChatPersistenceService.LoadSessions(testPath);
            loaded.Sessions.Should().ContainSingle()
                .Which.Id.Should().Be("preserved-session");
        }
        finally
        {
            CleanupAll(testPath);
        }
    }

    [Fact]
    public void LoadSessions_RepairsStaleSolutionPathMetadata()
    {
        var testPath = string.Format(@"F:\TestData\StaleMetadata{0}\Test.sln", Guid.NewGuid().ToString("N").Substring(0, 8));
        string legacyMain = LegacyMainFile(testPath);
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
            Directory.CreateDirectory(Path.GetDirectoryName(legacyMain)!);
            File.WriteAllText(legacyMain, staleJson);
            var loaded = ChatPersistenceService.LoadSessions(testPath);

            loaded.SolutionPath.Should().Be(testPath);
        }
        finally
        {
            CleanupAll(testPath);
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

        // 先保存（目录结构落盘）
        ChatPersistenceService.SaveSessions(testPath, container);
        Directory.Exists(ChatPersistenceService.GetStoragePath(testPath)).Should().BeTrue();

        // 删除（整个项目目录）
        ChatPersistenceService.DeleteAllSessions(testPath);

        Directory.Exists(ChatPersistenceService.GetStoragePath(testPath)).Should().BeFalse();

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
            ChatPersistenceService.LoadSessionInto(testPath, session);

            session.ActiveRun.Should().NotBeNull();
            session.ActiveRun!.TurnId.Should().Be("3f2a1b9c");
            session.ActiveRun.AgentType.Should().Be("Edit");
            session.ActiveRun.StartedAt.Should().Be(startedAt);
        }
        finally
        {
            CleanupAll(testPath);
        }
    }

    [Fact]
    public void DeleteAllSessions_NonExistentFile_DoesNotThrow()
    {
        var act = () => ChatPersistenceService.DeleteAllSessions(@"Z:\Never\Existed.sln");

        act.Should().NotThrow();
    }

    // ───────────────────────── 目录结构 + 按需加载新增用例 ─────────────────────────

    /// <summary>
    /// 旧单文件存储（proj_xxx.json + .ui.json）首次加载时自动迁移为目录结构：
    /// 索引/会话文件落盘、旧文件改名 .bak，再次加载不再重复迁移；按需加载后才填充 History 与界面树。
    /// </summary>
    [Fact]
    public void LoadSessions_LegacySingleFile_AutoMigratesToDirectory()
    {
        var testPath = string.Format(@"F:\TestData\LegacyMigrate{0}\Test.sln", Guid.NewGuid().ToString("N").Substring(0, 8));
        string legacyMain = LegacyMainFile(testPath);
        string legacyUi = LegacyUiFile(testPath);
        const string legacyJson = """
            {
              "solutionPath": "placeholder",
              "lastSaved": "2026-12-01T10:00:00",
              "activeSessionId": "s2",
              "knownGroups": [ "组A" ],
              "sessions": [
                {
                  "id": "s1",
                  "title": "旧会话一",
                  "apiHistory": [ { "role": "user", "content": "hi" } ],
                  "createdAt": "2026-12-01T10:00:00",
                  "lastActiveAt": "2026-12-01T10:00:00"
                },
                {
                  "id": "s2",
                  "title": "旧会话二",
                  "treeDataJson": "{\"nodes\":[{\"id\":\"n2\"}]}",
                  "createdAt": "2026-12-01T10:00:00",
                  "lastActiveAt": "2026-12-01T10:00:00"
                }
              ]
            }
            """;
        const string legacyUiJson = """
            { "schemaVersion": 1, "sessions": { "s1": "{\"nodes\":[{\"id\":\"n1\"}]}" } }
            """;

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(legacyMain)!);
            File.WriteAllText(legacyMain, legacyJson);
            File.WriteAllText(legacyUi, legacyUiJson);

            // 1) 首次加载：触发迁移，返回完整容器（顺序与容器级元数据保持）
            var migrated = ChatPersistenceService.LoadSessions(testPath);
            migrated.Sessions.Should().HaveCount(2);
            migrated.Sessions.Select(s => s.Id).Should().Equal("s1", "s2");
            migrated.ActiveSessionId.Should().Be("s2");
            migrated.KnownGroups.Should().Contain("组A");

            // 2) 目录结构已建立：index.json + 每会话一对文件
            File.Exists(IndexFile(testPath)).Should().BeTrue();
            File.Exists(SessionFile(testPath, "s1")).Should().BeTrue();
            File.Exists(SessionUiFile(testPath, "s1")).Should().BeTrue();
            File.Exists(SessionFile(testPath, "s2")).Should().BeTrue();
            File.Exists(SessionUiFile(testPath, "s2")).Should().BeTrue();

            // index 保留会话顺序与轻量元数据（按需加载会话列表的数据源）
            using (var indexDoc = JsonDocument.Parse(File.ReadAllText(IndexFile(testPath), Encoding.UTF8)))
            {
                var entries = indexDoc.RootElement.GetProperty("entries");
                entries.GetArrayLength().Should().Be(2);
                entries[0].GetProperty("id").GetString().Should().Be("s1");
                entries[0].GetProperty("title").GetString().Should().Be("旧会话一");
                entries[1].GetProperty("id").GetString().Should().Be("s2");
                entries[1].GetProperty("title").GetString().Should().Be("旧会话二");
            }

            // 3) 旧文件已改名 .bak 保留（可回滚）；再次加载不重复迁移，.bak 不再被动
            File.Exists(legacyMain).Should().BeFalse();
            File.Exists(legacyUi).Should().BeFalse();
            File.Exists(StoragePaths.LegacyBackupPath(legacyMain)).Should().BeTrue();
            var backupWriteTime = File.GetLastWriteTimeUtc(StoragePaths.LegacyBackupPath(legacyMain));

            var reloaded = ChatPersistenceService.LoadSessions(testPath);
            reloaded.Sessions.Should().HaveCount(2);
            reloaded.Sessions.All(s => s.History == null).Should().BeTrue("按需加载：LoadSessions 只构造壳会话");
            File.GetLastWriteTimeUtc(StoragePaths.LegacyBackupPath(legacyMain)).Should().Be(backupWriteTime);

            // 4) 按需加载后填充历史：旧字段已升级进 History，界面树已从 UI 文件回填
            var s1 = reloaded.Sessions.First(s => s.Id == "s1");
            ChatPersistenceService.LoadSessionInto(testPath, s1);
            s1.History.Should().NotBeNull();
            s1.History!.Entries.Should().ContainSingle().Which.Content.Should().Be("hi");
            s1.History!.TreeDataJson.Should().Be("{\"nodes\":[{\"id\":\"n1\"}]}");

            var s2 = reloaded.Sessions.First(s => s.Id == "s2");
            ChatPersistenceService.LoadSessionInto(testPath, s2);
            s2.History.Should().NotBeNull();
            s2.History!.TreeDataJson.Should().Be("{\"nodes\":[{\"id\":\"n2\"}]}");
            // 带界面树的会话不能被误判成未使用过的空壳
            ChatPersistenceService.IsUnusedEmptySession(s2).Should().BeFalse();
        }
        finally
        {
            CleanupAll(testPath);
        }
    }

    /// <summary>
    /// LoadSessions 只读 index.json，不触碰（也不因损坏而失败于）会话文件；
    /// 单个会话文件损坏时仅该会话降级保持壳状态，不影响其他会话与会话列表。
    /// </summary>
    [Fact]
    public void LoadSessions_OnlyReadsIndex_DoesNotTouchSessionFiles()
    {
        var testPath = string.Format(@"F:\TestData\IndexOnly{0}\Test.sln", Guid.NewGuid().ToString("N").Substring(0, 8));
        var original = new SessionsContainer
        {
            SolutionPath = testPath,
            ActiveSessionId = "good-session",
            Sessions = new List<ChatSession>
            {
                new()
                {
                    Id = "good-session",
                    Title = "好会话",
                    History = new SessionHistorySnapshot
                    {
                        Entries = new List<ContextEntryDto> { new() { Role = "user", Content = "hello" } },
                    },
                },
                new()
                {
                    Id = "bad-session",
                    Title = "坏会话",
                    History = new SessionHistorySnapshot
                    {
                        Entries = new List<ContextEntryDto> { new() { Role = "user", Content = "world" } },
                    },
                },
            },
        };

        try
        {
            ChatPersistenceService.SaveSessions(testPath, original);

            string goodPath = SessionFile(testPath, "good-session");
            string badPath = SessionFile(testPath, "bad-session");
            var goodWriteTime = File.GetLastWriteTimeUtc(goodPath);

            // 把一个会话文件写坏：列表阶段（LoadSessions）不应触碰任何会话文件
            File.WriteAllText(badPath, "{ broken json", Encoding.UTF8);

            var loaded = ChatPersistenceService.LoadSessions(testPath);

            loaded.Sessions.Should().HaveCount(2, "会话列表只依赖 index.json");
            File.GetLastWriteTimeUtc(goodPath).Should().Be(goodWriteTime, "LoadSessions 不应读写会话文件");

            var good = loaded.Sessions.First(s => s.Id == "good-session");
            ChatPersistenceService.LoadSessionInto(testPath, good);
            good.History.Should().NotBeNull();
            good.History!.Entries.Should().ContainSingle().Which.Content.Should().Be("hello");

            // 损坏文件：按需加载降级为保持壳状态，不抛出异常
            var bad = loaded.Sessions.First(s => s.Id == "bad-session");
            var act = () => ChatPersistenceService.LoadSessionInto(testPath, bad);
            act.Should().NotThrow();
            bad.History.Should().BeNull("读取失败时保持壳状态，等待下次重试");
        }
        finally
        {
            CleanupAll(testPath);
        }
    }

    /// <summary>
    /// 未加载守卫：保存时未按需加载过的壳会话不得写其会话文件（否则会用空 History 覆盖磁盘历史），
    /// 只更新 index.json 中的元数据；无变更的重复保存不重写文件（增量写入生效）。
    /// </summary>
    [Fact]
    public void SaveSessions_UnloadedShell_DoesNotOverwriteSessionFile()
    {
        var testPath = string.Format(@"F:\TestData\UnloadedGuard{0}\Test.sln", Guid.NewGuid().ToString("N").Substring(0, 8));
        var original = new SessionsContainer
        {
            SolutionPath = testPath,
            ActiveSessionId = "a",
            Sessions = new List<ChatSession>
            {
                new()
                {
                    Id = "a",
                    Title = "会话A",
                    History = new SessionHistorySnapshot
                    {
                        Entries = new List<ContextEntryDto> { new() { Role = "user", Content = "A-original" } },
                    },
                },
                new()
                {
                    Id = "b",
                    Title = "会话B",
                    History = new SessionHistorySnapshot
                    {
                        Entries = new List<ContextEntryDto> { new() { Role = "user", Content = "B-original" } },
                    },
                },
            },
        };

        try
        {
            ChatPersistenceService.SaveSessions(testPath, original);
            var loaded = ChatPersistenceService.LoadSessions(testPath);

            string aPath = SessionFile(testPath, "a");
            string aUiPath = SessionUiFile(testPath, "a");
            string bPath = SessionFile(testPath, "b");
            string bUiPath = SessionUiFile(testPath, "b");

            // 只加载 A；B 保持未加载的壳会话
            var a = loaded.Sessions.First(s => s.Id == "a");
            ChatPersistenceService.LoadSessionInto(testPath, a);
            a.Title = "会话A-已更新";
            a.History!.Entries.Add(new ContextEntryDto { Role = "assistant", Content = "A-new" });
            a.History.TreeDataJson = "{\"nodes\":[{\"id\":\"a-node\"}]}";

            var b = loaded.Sessions.First(s => s.Id == "b");
            b.Title = "会话B-改名";

            string bContentBefore = File.ReadAllText(bPath, Encoding.UTF8);
            string bUiContentBefore = File.ReadAllText(bUiPath, Encoding.UTF8);
            var bWriteTimeBefore = File.GetLastWriteTimeUtc(bPath);
            var bUiWriteTimeBefore = File.GetLastWriteTimeUtc(bUiPath);

            ChatPersistenceService.SaveSessions(testPath, loaded);

            // A（已加载且改动）：会话文件与 UI 文件都已更新
            File.ReadAllText(aPath, Encoding.UTF8).Should().Contain("A-new");
            File.ReadAllText(aUiPath, Encoding.UTF8).Should().Contain("a-node");

            // B（未加载）：两个文件内容与时间戳都不得改变，避免空 History 覆盖历史
            File.ReadAllText(bPath, Encoding.UTF8).Should().Be(bContentBefore);
            File.ReadAllText(bUiPath, Encoding.UTF8).Should().Be(bUiContentBefore);
            File.GetLastWriteTimeUtc(bPath).Should().Be(bWriteTimeBefore);
            File.GetLastWriteTimeUtc(bUiPath).Should().Be(bUiWriteTimeBefore);

            // index.json 仍更新了 B 的元数据（改名对会话列表可见）
            using (var indexDoc = JsonDocument.Parse(File.ReadAllText(IndexFile(testPath), Encoding.UTF8)))
            {
                indexDoc.RootElement.GetProperty("entries")[1].GetProperty("title").GetString().Should().Be("会话B-改名");
            }

            // 空容器保存仍被拒绝，已有数据不受影响
            ChatPersistenceService.SaveSessions(testPath, new SessionsContainer
            {
                SolutionPath = testPath,
                Sessions = new List<ChatSession>(),
            });
            ChatPersistenceService.LoadSessions(testPath).Sessions.Should().HaveCount(2);

            // 无变更的重复保存：已写盘文件不被重写（增量写入生效，时间戳不变）
            var aWriteTimeAfterFirstSave = File.GetLastWriteTimeUtc(aPath);
            var aUiWriteTimeAfterFirstSave = File.GetLastWriteTimeUtc(aUiPath);

            ChatPersistenceService.SaveSessions(testPath, loaded);

            File.GetLastWriteTimeUtc(aPath).Should().Be(aWriteTimeAfterFirstSave);
            File.GetLastWriteTimeUtc(aUiPath).Should().Be(aUiWriteTimeAfterFirstSave);
        }
        finally
        {
            CleanupAll(testPath);
        }
    }

    /// <summary>
    /// 回归：本进程内新建的会话（从未经过 LoadSessionInto 读盘）在内容增长后继续保存，
    /// 不得被未加载守卫跳过写盘；重新加载后必须读到最新内容，而不是首次写出的旧内容。
    /// <para>
    /// 对应缺陷：新建会话内完成任务后切走再切回，内容消失变成新对话。
    /// </para>
    /// </summary>
    [Fact]
    public void SaveSessions_NewlyCreatedSession_KeepsLatestContentAcrossReload()
    {
        var testPath = string.Format(@"F:\TestData\FreshSession{0}\Test.sln", Guid.NewGuid().ToString("N").Substring(0, 8));

        // 新建会话：模拟 CreateNewSessionInternal 创建的空会话（已登记为已加载，磁盘尚无文件）
        var newSession = new ChatSession
        {
            Id = "new-session",
            Title = string.Empty,
            CreatedAt = DateTime.Now,
            LastActiveAt = DateTime.Now,
        };
        ChatPersistenceService.MarkSessionLoaded(testPath, newSession.Id);

        // 未登记但内存已有 History 的会话：验证守卫放宽后（isLoaded=false && History!=null）仍可写盘
        var unregisteredSession = new ChatSession
        {
            Id = "unregistered-session",
            Title = string.Empty,
            CreatedAt = DateTime.Now,
            LastActiveAt = DateTime.Now,
            History = new SessionHistorySnapshot
            {
                Entries = new List<ContextEntryDto> { new() { Role = "user", Content = "unregistered-1" } },
            },
        };

        var container = new SessionsContainer
        {
            SolutionPath = testPath,
            ActiveSessionId = newSession.Id,
            Sessions = new List<ChatSession> { newSession, unregisteredSession },
        };

        try
        {
            // 第一次保存：新会话刚落盘（此时 History 为 null，只写出空壳文件）
            ChatPersistenceService.SaveSessions(testPath, container);
            File.Exists(SessionFile(testPath, newSession.Id)).Should().BeTrue("新建会话首次保存应写出会话文件");

            // 用户在会话内完成任务：内容只追加到内存对象（全程未调用 LoadSessionInto）
            newSession.History = new SessionHistorySnapshot
            {
                Entries = new List<ContextEntryDto>
                {
                    new() { Role = "user", Content = "任务指令" },
                    new() { Role = "assistant", Content = "任务完成结果" },
                },
                TreeDataJson = "{\"nodes\":[{\"id\":\"new-node\"}]}",
            };
            unregisteredSession.History!.Entries.Add(new ContextEntryDto { Role = "assistant", Content = "unregistered-2" });

            // 第二次保存：文件已存在，两处修复点共同保证内容仍能落盘
            ChatPersistenceService.SaveSessions(testPath, container);

            File.ReadAllText(SessionFile(testPath, newSession.Id), Encoding.UTF8).Should().Contain("任务完成结果",
                "已登记的新会话后续保存不得被未加载守卫跳过");
            File.ReadAllText(SessionUiFile(testPath, newSession.Id), Encoding.UTF8).Should().Contain("new-node",
                "界面树数据同样必须随会话一起更新");
            File.ReadAllText(SessionFile(testPath, unregisteredSession.Id), Encoding.UTF8).Should().Contain("unregistered-2",
                "内存已有 History 的会话即使未登记，也必须允许写盘");

            // 模拟「切走 → 切回」：从 index 重新加载壳会话再按需加载，内容应为任务完成后的最新状态
            var reloaded = ChatPersistenceService.LoadSessions(testPath);
            var reloadedNew = reloaded.Sessions.First(s => s.Id == newSession.Id);
            reloadedNew.History.Should().BeNull("LoadSessions 返回的应是未读盘的壳会话");

            ChatPersistenceService.LoadSessionInto(testPath, reloadedNew);

            reloadedNew.History.Should().NotBeNull();
            reloadedNew.History!.Entries.Select(e => e.Content).Should().Contain("任务完成结果",
                "切回后不得退回到首次写出的空内容");
            reloadedNew.History.TreeDataJson.Should().Contain("new-node", "界面树数据应随会话一起恢复");
        }
        finally
        {
            CleanupAll(testPath);
        }
    }

    // ───────────────────────── 测试辅助 ─────────────────────────

    /// <summary>该测试解决方案的 index.json 路径。</summary>
    private static string IndexFile(string testPath)
        => StoragePaths.IndexFilePath(ChatPersistenceService.GetStoragePath(testPath));

    /// <summary>指定会话的主数据文件路径（&lt;id&gt;.json）。</summary>
    private static string SessionFile(string testPath, string sessionId)
        => StoragePaths.SessionFilePath(ChatPersistenceService.GetStoragePath(testPath), sessionId);

    /// <summary>指定会话的 UI 树文件路径（&lt;id&gt;.ui.json）。</summary>
    private static string SessionUiFile(string testPath, string sessionId)
        => StoragePaths.SessionUiFilePath(ChatPersistenceService.GetStoragePath(testPath), sessionId);

    /// <summary>旧版单文件布局的主文件路径（&lt;ProjectKey&gt;.json）。</summary>
    private static string LegacyMainFile(string testPath)
        => StoragePaths.ProjectFilePath(StoragePaths.ConversationsDirectory, testPath);

    /// <summary>旧版单文件布局的 UI 文件路径（&lt;ProjectKey&gt;.ui.json）。</summary>
    private static string LegacyUiFile(string testPath)
        => Path.ChangeExtension(LegacyMainFile(testPath), ".ui.json");

    /// <summary>清理该测试解决方案产生的目录存储、旧单文件与 .bak 备份。</summary>
    private static void CleanupAll(string testPath)
    {
        ChatPersistenceService.DeleteAllSessions(testPath);
        TryDelete(LegacyMainFile(testPath));
        TryDelete(LegacyUiFile(testPath));
        TryDelete(StoragePaths.LegacyBackupPath(LegacyMainFile(testPath)));
        TryDelete(StoragePaths.LegacyBackupPath(LegacyUiFile(testPath)));
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch
        {
            // 清理失败不影响测试结论
        }
    }
}
