// Copyright (C) 2026 DNT_OF
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Reflection;
using System.Threading;

namespace EchoExpress.Services;

/// <summary>
/// SCP:SL 15.0 座机电话状态反射探测（14.x 下自动短路返回 null，15.0 下零热路径反射开销）。
/// </summary>
public static class LandlineCallProbe
{
    public const string ManagerTypeName = "PlayerRoles.Voice.LandlinePhones.LandlineCallManager";
    public const string SyncPhoneUsersMemberName = "SyncPhoneUsers";

    private static int _cacheState;
    private static IDictionary? _cachedStaticDict;
    private static MemberInfo? _cachedMember;
    private static readonly ConcurrentDictionary<(Type DictType, Type KeyType), MethodInfo?> FallbackContainsKeyCache = new();

    public static bool? TryIsOnLandline(object? referenceHub)
    {
        if (referenceHub == null)
            return null;

        int state = EnsureProbed();
        if (state == 1)
            return null;
        if (state == 2)
            return EvaluateIsOnLandline(_cachedStaticDict, referenceHub);

        if (!VoiceReflectionLookup.TryGetValue(_cachedMember, null, out object? dictObj))
            return null;

        return EvaluateIsOnLandline(dictObj, referenceHub);
    }

    public static bool? EvaluateIsOnLandline(object? syncPhoneUsersObj, object? referenceHub)
    {
        if (syncPhoneUsersObj == null || referenceHub == null)
            return null;

        try
        {
            if (syncPhoneUsersObj is IDictionary dict)
                return dict.Contains(referenceHub);

            MethodInfo? containsKey = FallbackContainsKeyCache.GetOrAdd(
                (syncPhoneUsersObj.GetType(), referenceHub.GetType()),
                key => FindCompatibleContainsKey(key.DictType, key.KeyType));
            if (containsKey != null)
            {
                object? res = containsKey.Invoke(syncPhoneUsersObj, new[] { referenceHub });
                if (res is bool b)
                    return b;
            }
        }
        catch { }

        return null;
    }

    private static MethodInfo? FindCompatibleContainsKey(Type dictType, Type keyType)
    {
        MethodInfo[] methods = dictType.GetMethods(BindingFlags.Public | BindingFlags.Instance);
        for (int i = 0; i < methods.Length; i++)
        {
            MethodInfo m = methods[i];
            if (m.IsGenericMethodDefinition || !string.Equals(m.Name, "ContainsKey", StringComparison.Ordinal))
                continue;
            if (m.ReturnType != typeof(bool))
                continue;
            ParameterInfo[] pars = m.GetParameters();
            if (pars.Length == 1 && pars[0].ParameterType.IsAssignableFrom(keyType))
                return m;
        }
        return null;
    }

    private static int EnsureProbed()
    {
        int state = Volatile.Read(ref _cacheState);
        if (state != 0)
            return state;

        Type? managerType = VoiceReflectionLookup.FindType(ManagerTypeName);
        MemberInfo? member = managerType != null
            ? VoiceReflectionLookup.FindMember(managerType, SyncPhoneUsersMemberName)
            : null;

        if (member == null)
        {
            Volatile.Write(ref _cacheState, 1);
            return 1;
        }

        if (member is FieldInfo fi && fi.IsStatic && fi.IsInitOnly &&
            VoiceReflectionLookup.TryGetValue(fi, null, out object? raw) &&
            raw is IDictionary dict)
        {
            _cachedStaticDict = dict;
            _cachedMember = member;
            Volatile.Write(ref _cacheState, 2);
            return 2;
        }

        _cachedMember = member;
        Volatile.Write(ref _cacheState, 3);
        return 3;
    }
}
