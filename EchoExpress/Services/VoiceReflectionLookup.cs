// Copyright (C) 2026 DNT_OF
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Reflection;

namespace EchoExpress.Services;

/// <summary>轻量跨程序集反射查找（供 15.0 座机电话状态探测使用，零 SLDataAPI 依赖）。</summary>
internal static class VoiceReflectionLookup
{
    private static readonly string[] PreferredAssemblies =
    {
        "Northwood.SCPSL",
        "Assembly-CSharp",
        "Assembly-CSharp-firstpass",
        "LabApi",
    };

    private static readonly ConcurrentDictionary<string, Type?> TypeCache = new(StringComparer.Ordinal);

    public static Type? FindType(string fullName)
    {
        if (string.IsNullOrWhiteSpace(fullName))
            return null;

        return TypeCache.GetOrAdd(fullName, name =>
        {
            try
            {
                Type? direct = Type.GetType(name, throwOnError: false);
                if (direct != null)
                    return direct;

                Assembly[] loaded = AppDomain.CurrentDomain.GetAssemblies();
                foreach (string pref in PreferredAssemblies)
                {
                    foreach (Assembly asm in loaded)
                    {
                        if (!string.Equals(SafeName(asm), pref, StringComparison.OrdinalIgnoreCase))
                            continue;
                        Type? hit = TryGetType(asm, name);
                        if (hit != null)
                            return hit;
                    }
                }

                foreach (Assembly asm in loaded)
                {
                    Type? hit = TryGetType(asm, name);
                    if (hit != null)
                        return hit;
                }
            }
            catch { }
            return null;
        });
    }

    public static MemberInfo? FindMember(Type? type, string name)
    {
        if (type == null || string.IsNullOrEmpty(name))
            return null;

        const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic |
                                   BindingFlags.Instance | BindingFlags.Static;
        try
        {
            PropertyInfo? prop = type.GetProperties(flags)
                .FirstOrDefault(p => p.Name == name && p.GetIndexParameters().Length == 0);
            if (prop != null)
                return prop;
            return type.GetField(name, flags);
        }
        catch
        {
            return null;
        }
    }

    public static bool TryGetValue(MemberInfo? member, object? target, out object? value)
    {
        value = null;
        try
        {
            switch (member)
            {
                case PropertyInfo p when p.CanRead:
                    value = p.GetValue(target, null);
                    return true;
                case FieldInfo f:
                    value = f.GetValue(target);
                    return true;
            }
        }
        catch { }
        return false;
    }

    private static string? SafeName(Assembly asm)
    {
        try { return asm.GetName().Name; }
        catch { return null; }
    }

    private static Type? TryGetType(Assembly asm, string name)
    {
        try { return asm.GetType(name, throwOnError: false); }
        catch { return null; }
    }
}
