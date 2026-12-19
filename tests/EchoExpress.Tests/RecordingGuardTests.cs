// Copyright (C) 2026 DNT_OF
// SPDX-License-Identifier: Apache-2.0

using System;
using System.IO;
using System.Linq;
using System.Text;
using EchoExpress;
using EchoExpress.Services;
using Newtonsoft.Json.Linq;
using Xunit;

namespace EchoExpress.Tests;

public sealed class RecordingGuardTests : IDisposable
{
    private readonly string _tempDir;

    public RecordingGuardTests()
    {
        VoiceLocalization.SetLanguage("zh-CN");
        RecordingFileGuard.ClearRegisteredPaths();
        _tempDir = Path.Combine(Path.GetTempPath(), "dntof_voice_guard_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        RecordingFileGuard.ClearRegisteredPaths();
        VoiceLocalization.SetLanguage("zh-CN");
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    [Theory]
    [InlineData("voice_round_1_20261205_120000.zip", true)]
    [InlineData("voice_round_1_20261205_120000.player_p7.wav", true)]
    [InlineData("voice_round_1_20261205_120000.player_n42.wav", true)]
    [InlineData("voice_round_1_20261205_120000.speakers.json", true)]
    [InlineData("voice_round_1_20261205_120000.timeline.log", true)]
    [InlineData("voice_round_1_20261205_120000.Proximity.wav", true)]
    [InlineData("replay_round_1_20261205_120000.json", true)]
    [InlineData("replay_round_1_20261205_120000.zip", true)]
    [InlineData("replay_round_1_20261205_120000.sldreplay.zip", true)]
    [InlineData("replay_round_1_20261205_120000.sldreplay.zip.sldtmp", true)]
    [InlineData("replay_round_1_20261205_120000.frames.jsonl.sldtmp", true)]
    [InlineData("voice_notes.txt", false)]
    [InlineData("replay_notes.txt", false)]
    [InlineData("my_voice_round_1.zip", false)]
    public void MatchesProtectedFileName_ProtectsVoiceAndReplayRoundPatterns(string name, bool expected)
    {
        Assert.Equal(expected, RecordingFileGuard.MatchesProtectedFileName(name, caseInsensitive: true));
        Assert.Equal(expected, RecordingFileGuard.MatchesProtectedFileName(name, caseInsensitive: false));
    }

    [Fact]
    public void MatchesProtectedFileName_RecordingPatternsHonorCaseInsensitiveFlag()
    {
        Assert.True(RecordingFileGuard.MatchesProtectedFileName("VOICE_ROUND_1.ZIP", caseInsensitive: true));
        Assert.True(RecordingFileGuard.MatchesProtectedFileName("Replay_Round_9.json", caseInsensitive: true));

        Assert.False(RecordingFileGuard.MatchesProtectedFileName("VOICE_ROUND_1.ZIP", caseInsensitive: false));
        Assert.False(RecordingFileGuard.MatchesProtectedFileName("Replay_Round_9.json", caseInsensitive: false));
    }

    [Fact]
    public void RegisterProtectedDirectory_ProtectsDirectoryAndDescendants_WithoutMatchingSiblingPrefix()
    {
        string voiceDir = Path.Combine(_tempDir, "VoiceRecords");
        string siblingDir = Path.Combine(_tempDir, "VoiceRecords2");
        Directory.CreateDirectory(voiceDir);
        Directory.CreateDirectory(siblingDir);

        RecordingFileGuard.RegisterProtectedDirectory(voiceDir + Path.DirectorySeparatorChar);

        Assert.True(RecordingFileGuard.IsProtected(voiceDir));
        Assert.True(RecordingFileGuard.IsProtected(voiceDir + Path.DirectorySeparatorChar));
        Assert.True(RecordingFileGuard.IsProtected(voiceDir + "/"));

        Assert.True(RecordingFileGuard.IsProtected(Path.Combine(voiceDir, "anything.txt")));
        Assert.True(RecordingFileGuard.IsProtected(Path.Combine(voiceDir, "nested", "deep", "notes.json")));

        string upperChild = Path.Combine(_tempDir, "VOICERECORDS", "anything.txt");
        Assert.True(RecordingFileGuard.IsProtected(upperChild, caseInsensitive: true));
        Assert.False(RecordingFileGuard.IsProtected(upperChild, caseInsensitive: false));

        Assert.False(RecordingFileGuard.IsProtected(siblingDir));
        Assert.False(RecordingFileGuard.IsProtected(Path.Combine(siblingDir, "config.yml")));
        Assert.False(RecordingFileGuard.IsProtected(Path.Combine(_tempDir, "VoiceRecords_backup", "ok.txt")));

        RecordingFileGuard.ClearRegisteredPaths();
        Assert.Empty(RecordingFileGuard.GetRegisteredDirectories());
        Assert.False(RecordingFileGuard.IsProtected(Path.Combine(voiceDir, "anything.txt")));
        Assert.True(RecordingFileGuard.IsProtected(Path.Combine(voiceDir, "voice_round_1.speakers.json")));
    }

    [Fact]
    public void FilterAllowedPaths_DropsRecordingPatternsAndProtectedDirectoryEntries()
    {
        string voiceDir = Path.Combine(_tempDir, "VoiceRecords");
        string siblingDir = Path.Combine(_tempDir, "VoiceRecords2");
        RecordingFileGuard.RegisterProtectedDirectory(voiceDir);

        string allowed1 = Path.Combine(_tempDir, "server.log");
        string allowed2 = Path.Combine(siblingDir, "notes.txt");
        string[] candidates =
        {
            allowed1,
            allowed2,
            Path.Combine(voiceDir, "arbitrary.txt"),
            Path.Combine(voiceDir, "sub", "data.json"),
            Path.Combine(_tempDir, "voice_round_5_20261205_120000.speakers.json"),
            Path.Combine(_tempDir, "voice_round_5_20261205_120000.player_p7.wav"),
            Path.Combine(_tempDir, "replay_round_5_20261205_120000.json"),
            Path.Combine(_tempDir, "replay_round_5_20261205_120000.sldreplay.zip"),
            Path.Combine(_tempDir, "replay_round_5_20261205_120000.frames.jsonl.sldtmp"),
        };

        string[] allowed = RecordingFileGuard.FilterAllowedPaths(candidates).ToArray();
        Assert.Equal(2, allowed.Length);
        Assert.Contains(allowed1, allowed);
        Assert.Contains(allowed2, allowed);
    }

    [Fact]
    public void RecordingCatalog_RemainsUnrestrictedForRecordingsAndProtectedDirectory()
    {
        string voiceDir = Path.Combine(_tempDir, "VoiceRecords");
        Directory.CreateDirectory(voiceDir);
        string recId = "voice_round_1_20261205_120000";
        string zipFile = Path.Combine(voiceDir, RecordingFiles.ZipFileName(recId));
        string sidecar = Path.Combine(voiceDir, RecordingFiles.SpeakersFileName(recId));
        File.WriteAllBytes(zipFile, new byte[] { 0x50, 0x4B, 0x03, 0x04 });
        File.WriteAllText(sidecar, "{\"version\":2}");

        RecordingFileGuard.RegisterProtectedDirectory(voiceDir);

        // 非特权访问被守卫拒绝
        Assert.Throws<ProtectedRecordingFileException>(() => RecordingFileGuard.EnsureAllowedForNonRoot(sidecar));

        // 录音专属目录服务仍可正常列出、解析并分块读取受保护目录中的录音 sidecar
        var catalog = new RecordingCatalog(voiceDir);
        var list = catalog.List(50, recordingEnabled: true);
        Assert.Equal(200, list.Status);
        var timeline = catalog.GetTimeline(recId);
        Assert.Equal(200, timeline.Status);
        var read = catalog.ReadChunk(recId, "speakers", 0, 1024, RecordingLimits.MinRecordingChunkBytes);
        Assert.Equal(200, read.Status);
        var readObj = JObject.FromObject(read.Data!);
        string decoded = Encoding.UTF8.GetString(Convert.FromBase64String((string)readObj["data_base64"]!));
        Assert.Contains("\"version\":2", decoded);
    }

    [Fact]
    public void RegisterProtectedDirectory_ProtectsReplaysDirectoryWithoutMatchingSibling()
    {
        string replaysDir = Path.Combine(_tempDir, "Replays");
        string siblingDir = Path.Combine(_tempDir, "Replays2");
        Directory.CreateDirectory(replaysDir);
        Directory.CreateDirectory(siblingDir);

        RecordingFileGuard.RegisterProtectedDirectory(replaysDir);

        Assert.True(RecordingFileGuard.IsProtected(replaysDir));
        Assert.True(RecordingFileGuard.IsProtected(Path.Combine(replaysDir, "replay_round_1_20261205_120000.sldreplay.zip")));
        Assert.True(RecordingFileGuard.IsProtected(Path.Combine(replaysDir, "replay_round_1_20261205_120000.frames.jsonl.sldtmp")));
        Assert.True(RecordingFileGuard.IsProtected(Path.Combine(replaysDir, "arbitrary.txt")));
        Assert.False(RecordingFileGuard.IsProtected(siblingDir));
        Assert.False(RecordingFileGuard.IsProtected(Path.Combine(siblingDir, "notes.txt")));
    }
}
