// Copyright (C) 2026 DNT_OF
// SPDX-License-Identifier: Apache-2.0

namespace EchoExpress.Services;

/// <summary>
/// 录音分块读取大小限制策略（独立剥离，不再依赖 SLDataAPI DangerLimits）。
/// </summary>
public static class RecordingLimits
{
    public const int DefaultRecordingChunkBytes = 4_194_304;      // 4 MiB
    public const int MinRecordingChunkBytes = 65_536;             // 64 KiB
    public const int MaxRecordingChunkBytes = 16_777_216;         // 16 MiB
    public const int DefaultReadChunkCap = 1_048_576;             // 1 MiB

    public static int ClampRecordingChunkBytes(long value)
    {
        if (value <= 0) return DefaultRecordingChunkBytes;
        if (value < MinRecordingChunkBytes) return MinRecordingChunkBytes;
        if (value > MaxRecordingChunkBytes) return MaxRecordingChunkBytes;
        return (int)value;
    }
}
