// Copyright (C) 2026 DNT_OF
// SPDX-License-Identifier: Apache-2.0

namespace EchoExpress.Services;

/// <summary>
/// SCP:SL 14.x / 15.0 语音有效频道映射辅助（对齐 15.0 StandardVoiceModule.ValidateReceive 优先级）。
/// </summary>
public static class VoiceCompat
{
    public static byte ResolveEffectiveVoiceChannel(byte rawChannel, bool intercomBroadcast, bool roundSummaryActive)
    {
        const byte VoiceChatChannelNone = 0;
        const byte VoiceChatChannelRoundSummary = 5;
        const byte VoiceChatChannelIntercom = 6;
        const byte VoiceChatChannelMimicry = 7;

        if (rawChannel == VoiceChatChannelNone)
            return VoiceChatChannelNone;

        if (roundSummaryActive)
            return rawChannel == VoiceChatChannelMimicry ? VoiceChatChannelMimicry : VoiceChatChannelRoundSummary;

        if (intercomBroadcast)
            return VoiceChatChannelIntercom;

        return rawChannel;
    }
}
