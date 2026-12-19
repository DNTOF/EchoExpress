// Copyright (C) 2026 DNT_OF
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;

namespace EchoExpress.Services;

/// <summary>
/// EchoExpress 独立双语本地化与稳定错误码常量（零 SLDataAPI 依赖）。
/// </summary>
public static class VoiceLocalization
{
    public const string ChineseSimplified = "zh-CN";
    public const string English = "en";
    public const string DefaultLanguage = ChineseSimplified;

    public const string CodeUnauthorized = "unauthorized";
    public const string CodeForbidden = "forbidden";
    public const string CodeNotFound = "not_found";
    public const string CodeInvalidArgument = "invalid_argument";
    public const string CodeBadRequest = "bad_request";
    public const string CodeInternalError = "internal_error";
    public const string CodeServiceUnavailable = "service_unavailable";
    public const string CodeTokenNotConfigured = "token_not_configured";
    public const string CodeDangerChunkTooLarge = "danger_chunk_too_large";
    public const string CodeInvalidRecordingId = "invalid_recording_id";
    public const string CodeRecordingNotFound = "recording_not_found";
    public const string CodeRecordingNotFinalized = "recording_not_finalized";
    public const string CodeRecordingSpeakersMissing = "recording_speakers_missing";
    public const string CodeRecordingFileMissing = "recording_file_missing";
    public const string CodeRecordingTrackNotFound = "recording_track_not_found";
    public const string CodeRecordingMixUnavailable = "recording_mix_unavailable";
    public const string CodeRangeNotSatisfiable = "range_not_satisfiable";

    private static volatile string _language = DefaultLanguage;

    public static string Language => _language;
    public static bool IsEnglish => string.Equals(_language, English, StringComparison.Ordinal);

    public static bool SetLanguage(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            _language = DefaultLanguage;
            return true;
        }

        string v = value!.Trim();
        if (string.Equals(v, ChineseSimplified, StringComparison.OrdinalIgnoreCase))
        {
            _language = ChineseSimplified;
            return true;
        }
        if (string.Equals(v, English, StringComparison.OrdinalIgnoreCase))
        {
            _language = English;
            return true;
        }

        _language = DefaultLanguage;
        return false;
    }

    public static string T(string zh, string en) => IsEnglish ? en : zh;

    public static string F(string zh, string en, params object?[] args) =>
        string.Format(IsEnglish ? en : zh, args);

    public static string InternalError => T("内部错误", "Internal error");

    public static string ProtectedRecordingFileForbidden =>
        T("未授权访问受保护的录音/取证文件", "Not authorized to access protected recording file");

    public static string DangerChunkTooLarge(long limitBytes) =>
        F("分块大小过大（超过单块上限 {0} 字节）",
          "Chunk size is too large (exceeds single-chunk limit {0} bytes)",
          limitBytes);

    private static readonly Dictionary<string, (string Zh, string En)> TeamNames =
        new(StringComparer.Ordinal)
        {
            ["SCPs"] = ("SCP", "SCP"),
            ["FoundationForces"] = ("基金会", "Foundation"),
            ["ClassD"] = ("D级", "Class-D"),
            ["ChaosInsurgency"] = ("混沌", "Chaos Insurgency"),
            ["Dead"] = ("观察者", "Spectators"),
            ["OtherAlive"] = ("其他", "Other"),
        };

    private static readonly Dictionary<string, (string Zh, string En)> DataRoleNames =
        new(StringComparer.Ordinal)
        {
            ["ClassD"] = ("D级人员", "Class-D Personnel"),
            ["Scientist"] = ("科学家", "Scientist"),
            ["FacilityGuard"] = ("保安", "Facility Guard"),
            ["NtfPrivate"] = ("九尾狐-士兵", "NTF Private"),
            ["NtfSergeant"] = ("九尾狐-中士", "NTF Sergeant"),
            ["NtfCaptain"] = ("九尾狐-指挥官", "NTF Captain"),
            ["ChaosConscript"] = ("混沌-征召兵", "Chaos Insurgency Conscript"),
            ["ChaosRifleman"] = ("混沌-步枪手", "Chaos Insurgency Rifleman"),
            ["ChaosMarauder"] = ("混沌-掠夺者", "Chaos Insurgency Marauder"),
            ["ChaosRepressor"] = ("混沌-镇压者", "Chaos Insurgency Repressor"),
            ["Scp173"] = ("SCP-173", "SCP-173"),
            ["Scp049"] = ("SCP-049", "SCP-049"),
            ["Scp096"] = ("SCP-096", "SCP-096"),
            ["Scp106"] = ("SCP-106", "SCP-106"),
            ["Scp939"] = ("SCP-939", "SCP-939"),
            ["Scp079"] = ("SCP-079", "SCP-079"),
            ["Scp3114"] = ("SCP-3114", "SCP-3114"),
            ["Scp953"] = ("SCP-953", "SCP-953"),
            ["Scp0492"] = ("SCP-049-2", "SCP-049-2"),
            ["DrivableChaosCar"] = ("混沌装甲车", "Chaos Insurgency Car"),
            ["Spectator"] = ("观察者", "Spectator"),
            ["Tutorial"] = ("教程", "Tutorial"),
            ["None"] = ("未分配", "Unassigned"),
        };

    private static readonly Dictionary<string, (string Zh, string En)> VoiceRoleNames =
        new(StringComparer.Ordinal)
        {
            ["ClassD"] = ("D级人员", "Class-D Personnel"),
            ["Scientist"] = ("科学家", "Scientist"),
            ["FacilityGuard"] = ("设施警卫", "Facility Guard"),
            ["NtfSpecialist"] = ("九尾狐-中士", "NTF Specialist"),
            ["NtfSergeant"] = ("九尾狐-军士", "NTF Sergeant"),
            ["NtfCaptain"] = ("九尾狐-队长", "NTF Captain"),
            ["NtfPrivate"] = ("九尾狐-列兵", "NTF Private"),
            ["ChaosConscript"] = ("混沌分裂者-征召兵", "Chaos Insurgency Conscript"),
            ["ChaosRifleman"] = ("混沌分裂者-步枪手", "Chaos Insurgency Rifleman"),
            ["ChaosMarauder"] = ("混沌分裂者-掠夺者", "Chaos Insurgency Marauder"),
            ["ChaosRepressor"] = ("混沌分裂者-镇压者", "Chaos Insurgency Repressor"),
            ["Scp049"] = ("SCP-049", "SCP-049"),
            ["Scp0492"] = ("SCP-049-2", "SCP-049-2"),
            ["Scp079"] = ("SCP-079", "SCP-079"),
            ["Scp096"] = ("SCP-096", "SCP-096"),
            ["Scp106"] = ("SCP-106", "SCP-106"),
            ["Scp173"] = ("SCP-173", "SCP-173"),
            ["Scp939"] = ("SCP-939", "SCP-939"),
            ["Scp3114"] = ("SCP-3114", "SCP-3114"),
            ["Scp953"] = ("SCP-953", "SCP-953"),
            ["DrivableChaosCar"] = ("混沌装甲车", "Chaos Insurgency Car"),
            ["Tutorial"] = ("教程角色", "Tutorial"),
            ["Spectator"] = ("旁观者", "Spectator"),
            ["Overwatch"] = ("观察者", "Overwatch"),
            ["Filmmaker"] = ("摄影者", "Filmmaker"),
        };

    private static readonly Dictionary<string, (string Zh, string En)> ZoneNames =
        new(StringComparer.Ordinal)
        {
            ["LightContainment"] = ("轻收容区", "Light Containment"),
            ["HeavyContainment"] = ("重收容区", "Heavy Containment"),
            ["Entrance"] = ("办公区", "Entrance Zone"),
            ["Surface"] = ("地表", "Surface"),
            ["Other"] = ("其他", "Other"),
            ["None"] = ("无", "None"),
        };

    private static readonly Dictionary<string, (string Zh, string En)> RoomNames =
        new(StringComparer.Ordinal)
        {
            ["SzExterior"] = ("地表外部", "Surface Exterior"),
            ["LczCheckpointC"] = ("轻收容区C检查点", "LCZ Checkpoint C"),
            ["HczCheckpointC"] = ("重收容区C检查点", "HCZ Checkpoint C"),
            ["LczGreenhouse2"] = ("轻收容区温室2 (VT-01)", "LCZ Greenhouse 2 (VT-01)"),
            ["SzGateA"] = ("地表A门", "Surface Gate A"),
            ["SzGateB"] = ("地表B门", "Surface Gate B"),
            ["SzCassie"] = ("地表CASSIE室", "Surface CASSIE Room"),
            ["SzGarage"] = ("地表车库", "Surface Garage"),
        };

    public static string TeamText(string? teamName)
    {
        if (teamName != null && TeamNames.TryGetValue(teamName, out var v))
            return T(v.Zh, v.En);
        return T("未知", "Unknown");
    }

    public static string DataRoleText(string? roleName, int numericValue)
    {
        if (roleName != null && DataRoleNames.TryGetValue(roleName, out var v))
            return T(v.Zh, v.En);
        return IsEnglish ? "Unknown" : $"未知({numericValue})";
    }

    public static string VoiceRoleText(string? roleName)
    {
        if (roleName != null && VoiceRoleNames.TryGetValue(roleName, out var v))
            return T(v.Zh, v.En);
        return roleName ?? "";
    }

    public static string ZoneText(string? zoneName)
    {
        if (zoneName != null && ZoneNames.TryGetValue(zoneName, out var v))
            return T(v.Zh, v.En);
        return zoneName ?? "";
    }

    public static string RoomText(string? roomName)
    {
        if (roomName != null && RoomNames.TryGetValue(roomName, out var v))
            return T(v.Zh, v.En);
        return roomName ?? "";
    }

    public static string ItemText(string? itemName) => itemName ?? "";
}
