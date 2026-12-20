// Copyright (C) 2026 DNT_OF
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Reflection;

namespace EchoExpress.Bridge;

/// <summary>
/// 基于运行时反射的 SLDataAPI 桥接适配器（零编译期依赖 SLDataAPI.dll 或任何游戏 DLL）。
///
/// 行为契约：
///   1. 自动在当前 AppDomain 已加载程序集中探测 <c>SLDataAPI.Integrations.PluginEndpointRegistry</c>；
///   2. 若同进程未加载 SLDataAPI，静默返回 <see cref="BridgeMode.Standalone"/>（零异常、零强引用）；
///   3. 若存在 SLDataAPI，通过反射构造 <c>AdaptedRoute</c> / <c>AdaptedAction</c> 并调用
///      <c>TryRegister</c> 与 <c>TryRegisterActions</c>；
///   4. 若遇到旧版 SLDataAPI 缺少 <c>TryRegisterActions</c>（或动作注册被拒绝），优雅降级为
///      <see cref="BridgeMode.AttachedReadOnly"/> 并记录日志，不抛异常、不撤销只读挂载；
///   5. 停用/卸载时调用 <see cref="Detach"/> 触发宿主 <c>Unregister</c> 安全清理；
///   6. 提供注入 <c>Type? registryType</c> 的构造函数，便于单元测试直接用模拟 Registry 做全链路覆盖。
/// </summary>
public sealed class SlDataApiBridgeAdapter : IDisposable
{
    public const string DefaultRegistryTypeName = "SLDataAPI.Integrations.PluginEndpointRegistry";

    private static readonly MethodInfo InvokeRouteHelperMethod =
        typeof(SlDataApiBridgeAdapter).GetMethod(
            nameof(InvokeBridgeRoute),
            BindingFlags.Static | BindingFlags.NonPublic)!;

    private static readonly MethodInfo InvokeActionHelperMethod =
        typeof(SlDataApiBridgeAdapter).GetMethod(
            nameof(InvokeBridgeAction),
            BindingFlags.Static | BindingFlags.NonPublic)!;

    private readonly object _gate = new object();
    private readonly object _lifecycleLock = new object();
    private readonly IBridgeLogger _logger;
    private readonly bool _useExplicitRegistryType;
    private readonly Type? _explicitRegistryType;

    private Type? _attachedRegistryType;
    private MethodInfo? _recordingUsagePublishMethod;
    private string? _registeredId;
    private BridgeMode _mode = BridgeMode.Standalone;
    private string? _lastError;
    private bool _disposed;

    /// <summary>自动探测当前 AppDomain 中是否加载了 SLDataAPI。</summary>
    public SlDataApiBridgeAdapter(IBridgeLogger? logger = null)
    {
        _logger = logger ?? NullBridgeLogger.Instance;
        _useExplicitRegistryType = false;
        _explicitRegistryType = null;
    }

    /// <summary>
    /// 使用显式注入的模拟或真实 Registry 类型（传 <c>null</c> 表示强制模拟未加载 SLDataAPI 的独立运行模式）。
    /// </summary>
    public SlDataApiBridgeAdapter(Type? registryType, IBridgeLogger? logger = null)
    {
        _logger = logger ?? NullBridgeLogger.Instance;
        _useExplicitRegistryType = true;
        _explicitRegistryType = registryType;
    }

    public BridgeMode Mode
    {
        get
        {
            lock (_gate)
                return _mode;
        }
    }

    public bool IsAttached
    {
        get
        {
            lock (_gate)
                return _mode == BridgeMode.AttachedFull || _mode == BridgeMode.AttachedReadOnly;
        }
    }

    public string? RegisteredId
    {
        get
        {
            lock (_gate)
                return _registeredId;
        }
    }

    public string? LastError
    {
        get
        {
            lock (_gate)
                return _lastError;
        }
    }

    /// <summary>
    /// 探测当前 AppDomain 中是否已加载 <c>SLDataAPI.Integrations.PluginEndpointRegistry</c>。
    /// </summary>
    public static Type? DiscoverRegistryType(string registryTypeName = DefaultRegistryTypeName)
    {
        if (string.IsNullOrWhiteSpace(registryTypeName))
            return null;

        Assembly[] assemblies;
        try
        {
            assemblies = AppDomain.CurrentDomain.GetAssemblies();
        }
        catch
        {
            return null;
        }

        // 优先检查名为 SLDataAPI 的程序集，再扫描其余已加载程序集
        for (int i = 0; i < assemblies.Length; i++)
        {
            Assembly asm = assemblies[i];
            if (string.Equals(SafeAssemblyName(asm), "SLDataAPI", StringComparison.OrdinalIgnoreCase))
            {
                Type? found = TryGetTypeSafe(asm, registryTypeName);
                if (found != null)
                    return found;
            }
        }

        for (int i = 0; i < assemblies.Length; i++)
        {
            Type? found = TryGetTypeSafe(assemblies[i], registryTypeName);
            if (found != null)
                return found;
        }

        return null;
    }

    /// <summary>
    /// 尝试将插件注册到同进程 SLDataAPI；未检测到 SLDataAPI 时返回 Standalone。
    /// </summary>
    public BridgeAttachResult TryAttach(BridgeRegistration registration)
    {
        if (registration == null)
            throw new ArgumentNullException(nameof(registration));

        lock (_lifecycleLock)
        {
            lock (_gate)
            {
                if (_disposed)
                    return BridgeAttachResult.Failed("bridge adapter is disposed");
            }

            if (string.IsNullOrWhiteSpace(registration.Id) || string.IsNullOrWhiteSpace(registration.Name))
            {
                const string msg = "invalid registration: Id and Name are required";
                SetState(BridgeMode.Failed, null, null, msg);
                _logger.Warn($"[EchoExpress.Bridge] {msg}");
                return BridgeAttachResult.Failed(msg);
            }

            // 若此前已挂载，先清理旧注册避免重复 ID 冲突
            if (IsAttached)
                DetachLocked();

            Type? registryType = _useExplicitRegistryType
                ? _explicitRegistryType
                : DiscoverRegistryType();

            if (registryType == null)
            {
                SetState(BridgeMode.Standalone, null, null, null);
                _logger.Info($"[EchoExpress.Bridge] 未检测到 SLDataAPI，'{registration.Id}' 将以独立模式运行（Standalone）。");
                return BridgeAttachResult.Standalone();
            }

            MethodInfo? tryRegister = FindTryRegisterMethod(registryType);
            if (tryRegister == null)
            {
                string msg = $"registry type '{registryType.FullName}' does not expose a compatible TryRegister method";
                SetState(BridgeMode.Failed, null, null, msg);
                _logger.Warn($"[EchoExpress.Bridge] {msg}");
                return BridgeAttachResult.Failed(msg);
            }

            try
            {
                ParameterInfo[] regParams = tryRegister.GetParameters();
                object? adaptedRoutes = BuildAdaptedRoutes(regParams[5].ParameterType, registration.Routes);
                string[] capabilities = ToStringArray(registration.Capabilities);

                object?[] regArgs =
                {
                    registration.Id,
                    registration.Name,
                    registration.Version ?? "",
                    capabilities,
                    registration.StatusCallback,
                    adaptedRoutes,
                    "",
                };

                object? regReturn = tryRegister.Invoke(null, regArgs);
                bool regOk = regReturn is bool b && b;
                string regError = regArgs[6] as string ?? "";

                if (!regOk)
                {
                    string err = string.IsNullOrWhiteSpace(regError) ? "TryRegister returned false" : regError;
                    SetState(BridgeMode.Failed, null, null, err);
                    _logger.Warn($"[EchoExpress.Bridge] 向 SLDataAPI 注册 '{registration.Id}' 失败: {err}");
                    return BridgeAttachResult.Failed(err);
                }

                // 基础注册已成功
                bool hasActions = registration.Actions != null && registration.Actions.Count > 0;
                if (!hasActions)
                {
                    SetState(BridgeMode.AttachedFull, registryType, registration.Id, null);
                    _logger.Info($"[EchoExpress.Bridge] '{registration.Id}' 已挂载至 SLDataAPI（routes={registration.Routes?.Count ?? 0}, actions=0）。");
                    return BridgeAttachResult.AttachedFull();
                }

                MethodInfo? tryRegisterActions = FindTryRegisterActionsMethod(registryType);
                if (tryRegisterActions == null)
                {
                    const string degradeReason = "host SLDataAPI does not support TryRegisterActions; degraded to read-only";
                    SetState(BridgeMode.AttachedReadOnly, registryType, registration.Id, degradeReason);
                    _logger.Warn($"[EchoExpress.Bridge] 宿主 SLDataAPI 缺少 TryRegisterActions，'{registration.Id}' 已优雅降级为只读挂载。");
                    return BridgeAttachResult.AttachedReadOnly(degradeReason);
                }

                try
                {
                    ParameterInfo[] actParams = tryRegisterActions.GetParameters();
                    Type? adaptedActionExceptionType = FindAdaptedActionExceptionType(registryType);
                    object? adaptedActions = BuildAdaptedActions(
                        actParams[1].ParameterType,
                        registration.Actions!,
                        adaptedActionExceptionType);

                    object?[] actArgs = { registration.Id, adaptedActions, "" };
                    object? actReturn = tryRegisterActions.Invoke(null, actArgs);
                    bool actOk = actReturn is bool ab && ab;
                    string actError = actArgs[2] as string ?? "";

                    if (!actOk)
                    {
                        string reason = string.IsNullOrWhiteSpace(actError)
                            ? "TryRegisterActions returned false; degraded to read-only"
                            : actError;
                        SetState(BridgeMode.AttachedReadOnly, registryType, registration.Id, reason);
                        _logger.Warn($"[EchoExpress.Bridge] '{registration.Id}' 动作路由注册失败（{reason}），已优雅降级为只读挂载。");
                        return BridgeAttachResult.AttachedReadOnly(reason);
                    }

                    SetState(BridgeMode.AttachedFull, registryType, registration.Id, null);
                    _logger.Info($"[EchoExpress.Bridge] '{registration.Id}' 已完整挂载至 SLDataAPI（routes={registration.Routes?.Count ?? 0}, actions={registration.Actions!.Count}）。");
                    return BridgeAttachResult.AttachedFull();
                }
                catch (TargetInvocationException tie) when (tie.InnerException is MissingMethodException or TypeLoadException)
                {
                    string reason = $"host SLDataAPI actions incompatible ({tie.InnerException.GetType().Name}); degraded to read-only";
                    SetState(BridgeMode.AttachedReadOnly, registryType, registration.Id, reason);
                    _logger.Warn($"[EchoExpress.Bridge] '{registration.Id}' 宿主动作接口不兼容，已优雅降级为只读挂载: {tie.InnerException.Message}");
                    return BridgeAttachResult.AttachedReadOnly(reason);
                }
                catch (Exception actEx)
                {
                    Exception root = Unwrap(actEx);
                    string reason = $"TryRegisterActions threw {root.GetType().Name}: {root.Message}";
                    SetState(BridgeMode.AttachedReadOnly, registryType, registration.Id, reason);
                    _logger.Warn($"[EchoExpress.Bridge] '{registration.Id}' 动作路由注册异常，已优雅降级为只读挂载: {root.Message}");
                    return BridgeAttachResult.AttachedReadOnly(reason);
                }
            }
            catch (Exception ex)
            {
                Exception root = Unwrap(ex);
                string err = $"{root.GetType().Name}: {root.Message}";
                SetState(BridgeMode.Failed, null, null, err);
                _logger.Error($"[EchoExpress.Bridge] 向 SLDataAPI 注册 '{registration.Id}' 时发生异常: {err}");
                return BridgeAttachResult.Failed(err);
            }
        }
    }

    /// <summary>
    /// 从 SLDataAPI 注销当前插件（幂等、安全、不抛异常）。
    /// </summary>
    public bool Detach()
    {
        lock (_lifecycleLock)
            return DetachLocked();
    }

    public void Dispose()
    {
        lock (_lifecycleLock)
        {
            lock (_gate)
                _disposed = true;
            DetachLocked();
        }
    }

    private bool DetachLocked()
    {
        Type? registryType;
        string? registeredId;

        lock (_gate)
        {
            registryType = _attachedRegistryType;
            registeredId = _registeredId;
            _attachedRegistryType = null;
            _recordingUsagePublishMethod = null;
            _registeredId = null;
            _mode = BridgeMode.Standalone;
            _lastError = null;
        }

        if (registryType == null || string.IsNullOrEmpty(registeredId))
            return false;

        try
        {
            MethodInfo? unregister = FindUnregisterMethod(registryType);
            if (unregister == null)
                return false;

            object? res = unregister.Invoke(null, new object?[] { registeredId });
            bool removed = res is bool b && b;
            _logger.Info($"[EchoExpress.Bridge] '{registeredId}' 已从 SLDataAPI 注销（removed={removed}）。");
            return removed;
        }
        catch (Exception ex)
        {
            Exception root = Unwrap(ex);
            _logger.Warn($"[EchoExpress.Bridge] 从 SLDataAPI 注销 '{registeredId}' 异常（已忽略）: {root.Message}");
            return false;
        }
    }

    /// <summary>
    /// 向同进程 SLDataAPI.Integrations.RecordingUsageBridge 推送录音目录占用状态与状态跃迁（none / exceeded / recovered）。
    /// 未挂载或宿主为不支持该桥接的旧版 SLDataAPI 时静默返回 false。
    /// </summary>
    public bool PublishRecordingUsage(string payloadJson, string transition)
    {
        MethodInfo? publishMethod;
        string? registeredId;
        lock (_gate)
        {
            if (_mode != BridgeMode.AttachedFull && _mode != BridgeMode.AttachedReadOnly)
                return false;
            publishMethod = _recordingUsagePublishMethod;
            registeredId = _registeredId;
        }

        if (publishMethod == null || string.IsNullOrEmpty(registeredId) || string.IsNullOrWhiteSpace(payloadJson))
            return false;

        try
        {
            object? res = publishMethod.Invoke(null, new object?[] { registeredId, payloadJson, transition ?? "none" });
            return res is bool b && b;
        }
        catch (Exception ex)
        {
            Exception root = Unwrap(ex);
            _logger.Warn($"[EchoExpress.Bridge] 推送录音占用状态至 SLDataAPI 异常（已忽略）: {root.Message}");
            return false;
        }
    }

    private void SetState(BridgeMode mode, Type? registryType, string? registeredId, string? error)
    {
        MethodInfo? usagePublish = (mode == BridgeMode.AttachedFull || mode == BridgeMode.AttachedReadOnly) && registryType != null
            ? FindRecordingUsagePublishMethod(registryType)
            : null;
        lock (_gate)
        {
            _mode = mode;
            _attachedRegistryType = registryType;
            _recordingUsagePublishMethod = usagePublish;
            _registeredId = registeredId;
            _lastError = error;
        }
    }

    // ────────────────── 反射签名解析 ──────────────────

    private static MethodInfo? FindTryRegisterMethod(Type registryType)
    {
        MethodInfo[] methods = registryType.GetMethods(BindingFlags.Public | BindingFlags.Static);
        for (int i = 0; i < methods.Length; i++)
        {
            MethodInfo m = methods[i];
            if (m.IsGenericMethodDefinition || !string.Equals(m.Name, "TryRegister", StringComparison.Ordinal))
                continue;
            if (m.ReturnType != typeof(bool))
                continue;

            ParameterInfo[] p = m.GetParameters();
            if (p.Length != 7)
                continue;
            if (p[0].ParameterType != typeof(string) ||
                p[1].ParameterType != typeof(string) ||
                p[2].ParameterType != typeof(string))
                continue;
            if (!p[3].ParameterType.IsAssignableFrom(typeof(string[])))
                continue;
            if (!p[4].ParameterType.IsAssignableFrom(typeof(Func<string?>)))
                continue;
            if (!IsCompatibleAdaptedCollectionParam(p[5].ParameterType, isAction: false))
                continue;
            if (!p[6].IsOut || p[6].ParameterType != typeof(string).MakeByRefType())
                continue;

            return m;
        }
        return null;
    }

    private static MethodInfo? FindTryRegisterActionsMethod(Type registryType)
    {
        MethodInfo[] methods = registryType.GetMethods(BindingFlags.Public | BindingFlags.Static);
        for (int i = 0; i < methods.Length; i++)
        {
            MethodInfo m = methods[i];
            if (m.IsGenericMethodDefinition || !string.Equals(m.Name, "TryRegisterActions", StringComparison.Ordinal))
                continue;
            if (m.ReturnType != typeof(bool))
                continue;

            ParameterInfo[] p = m.GetParameters();
            if (p.Length != 3)
                continue;
            if (p[0].ParameterType != typeof(string))
                continue;
            if (!IsCompatibleAdaptedCollectionParam(p[1].ParameterType, isAction: true))
                continue;
            if (!p[2].IsOut || p[2].ParameterType != typeof(string).MakeByRefType())
                continue;

            return m;
        }
        return null;
    }

    private static bool IsCompatibleAdaptedCollectionParam(Type paramType, bool isAction)
    {
        Type? elementType = ExtractEnumerableElementType(paramType);
        if (elementType == null || elementType.IsAbstract || elementType.IsInterface || elementType.IsValueType)
            return false;
        if (elementType.GetConstructor(Type.EmptyTypes) == null)
            return false;

        Type listType = typeof(List<>).MakeGenericType(elementType);
        if (!paramType.IsAssignableFrom(listType))
            return false;

        PropertyInfo? pathProp = elementType.GetProperty("Path", BindingFlags.Public | BindingFlags.Instance);
        PropertyInfo? handlerProp = elementType.GetProperty("Handler", BindingFlags.Public | BindingFlags.Instance);
        if (pathProp == null || !pathProp.CanWrite || pathProp.PropertyType != typeof(string))
            return false;
        if (handlerProp == null || !handlerProp.CanWrite)
            return false;

        return isAction
            ? IsCompatibleActionDelegateType(handlerProp.PropertyType)
            : IsCompatibleRouteDelegateType(handlerProp.PropertyType);
    }

    private static bool IsCompatibleRouteDelegateType(Type delegateType)
    {
        if (!typeof(Delegate).IsAssignableFrom(delegateType))
            return false;
        MethodInfo? invoke = delegateType.GetMethod("Invoke");
        if (invoke == null || invoke.ReturnType != typeof(string))
            return false;
        ParameterInfo[] pars = invoke.GetParameters();
        if (pars.Length == 0)
            return true;
        return pars.Length == 1 && !pars[0].ParameterType.IsByRef;
    }

    private static bool IsCompatibleActionDelegateType(Type delegateType)
    {
        if (!typeof(Delegate).IsAssignableFrom(delegateType))
            return false;
        MethodInfo? invoke = delegateType.GetMethod("Invoke");
        if (invoke == null || invoke.ReturnType != typeof(string))
            return false;
        ParameterInfo[] pars = invoke.GetParameters();
        return pars.Length == 1 && !pars[0].ParameterType.IsByRef;
    }

    private static string[] ToStringArray(IReadOnlyList<string>? items)
    {
        if (items == null || items.Count == 0)
            return Array.Empty<string>();
        if (items is string[] arr)
            return arr;
        string[] copy = new string[items.Count];
        for (int i = 0; i < items.Count; i++)
            copy[i] = items[i];
        return copy;
    }

    private static MethodInfo? FindUnregisterMethod(Type registryType)
    {
        MethodInfo? m = registryType.GetMethod(
            "Unregister",
            BindingFlags.Public | BindingFlags.Static,
            binder: null,
            types: new[] { typeof(string) },
            modifiers: null);
        return m;
    }

    private static Type? FindAdaptedActionExceptionType(Type registryType)
    {
        if (registryType.DeclaringType != null)
        {
            Type? nested = registryType.DeclaringType.GetNestedType(
                "AdaptedActionException",
                BindingFlags.Public | BindingFlags.NonPublic);
            if (nested != null && typeof(Exception).IsAssignableFrom(nested))
                return nested;
        }

        string? ns = registryType.Namespace;
        if (!string.IsNullOrEmpty(ns))
        {
            Type? sibling = TryGetTypeSafe(registryType.Assembly, ns + ".AdaptedActionException");
            if (sibling != null && typeof(Exception).IsAssignableFrom(sibling))
                return sibling;
        }

        Type? canonical = TryGetTypeSafe(registryType.Assembly, "SLDataAPI.Integrations.AdaptedActionException");
        return canonical != null && typeof(Exception).IsAssignableFrom(canonical) ? canonical : null;
    }

    private static MethodInfo? FindRecordingUsagePublishMethod(Type registryType)
    {
        Type? bridgeType = FindRecordingUsageBridgeType(registryType);
        if (bridgeType == null)
            return null;

        MethodInfo? m = bridgeType.GetMethod(
            "Publish",
            BindingFlags.Public | BindingFlags.Static,
            binder: null,
            types: new[] { typeof(string), typeof(string), typeof(string) },
            modifiers: null);
        return m != null && m.ReturnType == typeof(bool) ? m : null;
    }

    private static Type? FindRecordingUsageBridgeType(Type registryType)
    {
        if (registryType.DeclaringType != null)
        {
            Type? nested = registryType.DeclaringType.GetNestedType(
                "RecordingUsageBridge",
                BindingFlags.Public | BindingFlags.NonPublic);
            if (nested != null)
                return nested;
        }

        string? ns = registryType.Namespace;
        if (!string.IsNullOrEmpty(ns))
        {
            Type? sibling = TryGetTypeSafe(registryType.Assembly, ns + ".RecordingUsageBridge");
            if (sibling != null)
                return sibling;
        }

        return TryGetTypeSafe(registryType.Assembly, "SLDataAPI.Integrations.RecordingUsageBridge");
    }

    // ────────────────── 动态 DTO 与委托适配 ──────────────────

    private static object? BuildAdaptedRoutes(Type enumerableRouteParamType, IReadOnlyList<BridgeRoute>? routes)
    {
        Type? elementType = ExtractEnumerableElementType(enumerableRouteParamType);
        if (elementType == null)
            return null;

        Type listType = typeof(List<>).MakeGenericType(elementType);
        var list = (IList)Activator.CreateInstance(listType)!;
        if (routes == null || routes.Count == 0)
            return list;

        PropertyInfo? pathProp = elementType.GetProperty("Path", BindingFlags.Public | BindingFlags.Instance);
        PropertyInfo? handlerProp = elementType.GetProperty("Handler", BindingFlags.Public | BindingFlags.Instance);
        if (pathProp == null || !pathProp.CanWrite || pathProp.PropertyType != typeof(string))
            throw new InvalidOperationException($"adapted route type '{elementType.FullName}' lacks a writable string Path property");
        if (handlerProp == null || !handlerProp.CanWrite)
            throw new InvalidOperationException($"adapted route type '{elementType.FullName}' lacks a writable Handler property");

        for (int i = 0; i < routes.Count; i++)
        {
            BridgeRoute route = routes[i];
            if (route == null || string.IsNullOrWhiteSpace(route.Path) || route.Handler == null)
                continue;

            Delegate? del = BuildRouteDelegate(handlerProp.PropertyType, route);
            if (del == null)
                throw new InvalidOperationException($"adapted route Handler delegate '{handlerProp.PropertyType.FullName}' is incompatible");

            object adapted = Activator.CreateInstance(elementType)!;
            pathProp.SetValue(adapted, route.Path);
            handlerProp.SetValue(adapted, del);

            list.Add(adapted);
        }

        return list;
    }

    private static object? BuildAdaptedActions(
        Type enumerableActionParamType,
        IReadOnlyList<BridgeAction> actions,
        Type? adaptedActionExceptionType)
    {
        Type? elementType = ExtractEnumerableElementType(enumerableActionParamType);
        if (elementType == null)
            return null;

        Type listType = typeof(List<>).MakeGenericType(elementType);
        var list = (IList)Activator.CreateInstance(listType)!;

        PropertyInfo? pathProp = elementType.GetProperty("Path", BindingFlags.Public | BindingFlags.Instance);
        PropertyInfo? descProp = elementType.GetProperty("Description", BindingFlags.Public | BindingFlags.Instance);
        PropertyInfo? handlerProp = elementType.GetProperty("Handler", BindingFlags.Public | BindingFlags.Instance);
        if (pathProp == null || !pathProp.CanWrite || pathProp.PropertyType != typeof(string))
            throw new InvalidOperationException($"adapted action type '{elementType.FullName}' lacks a writable string Path property");
        if (handlerProp == null || !handlerProp.CanWrite)
            throw new InvalidOperationException($"adapted action type '{elementType.FullName}' lacks a writable Handler property");

        for (int i = 0; i < actions.Count; i++)
        {
            BridgeAction action = actions[i];
            if (action == null || string.IsNullOrWhiteSpace(action.Path) || action.Handler == null)
                continue;

            Delegate? del = BuildActionDelegate(handlerProp.PropertyType, action, adaptedActionExceptionType);
            if (del == null)
                throw new InvalidOperationException($"adapted action Handler delegate '{handlerProp.PropertyType.FullName}' is incompatible");

            object adapted = Activator.CreateInstance(elementType)!;
            pathProp.SetValue(adapted, action.Path);
            if (descProp != null && descProp.CanWrite && descProp.PropertyType == typeof(string))
                descProp.SetValue(adapted, action.Description ?? "");
            handlerProp.SetValue(adapted, del);

            list.Add(adapted);
        }

        return list;
    }

    private static Delegate? BuildRouteDelegate(Type delegateType, BridgeRoute route)
    {
        if (!IsCompatibleRouteDelegateType(delegateType))
            return null;

        MethodInfo invoke = delegateType.GetMethod("Invoke")!;
        ParameterInfo[] pars = invoke.GetParameters();
        if (pars.Length == 1)
        {
            ParameterExpression reqParam = Expression.Parameter(pars[0].ParameterType, "req");
            Expression call = Expression.Call(
                InvokeRouteHelperMethod,
                Expression.Constant(route),
                Expression.Convert(reqParam, typeof(object)));
            return Expression.Lambda(delegateType, call, reqParam).Compile();
        }
        if (pars.Length == 0)
        {
            Expression call = Expression.Call(
                InvokeRouteHelperMethod,
                Expression.Constant(route),
                Expression.Constant(null, typeof(object)));
            return Expression.Lambda(delegateType, call).Compile();
        }

        return null;
    }

    private static Delegate? BuildActionDelegate(
        Type delegateType,
        BridgeAction action,
        Type? adaptedActionExceptionType)
    {
        if (!IsCompatibleActionDelegateType(delegateType))
            return null;

        MethodInfo invoke = delegateType.GetMethod("Invoke")!;
        ParameterInfo[] pars = invoke.GetParameters();
        ParameterExpression reqParam = Expression.Parameter(pars[0].ParameterType, "req");
        Expression call = Expression.Call(
            InvokeActionHelperMethod,
            Expression.Constant(action),
            Expression.Convert(reqParam, typeof(object)),
            Expression.Constant(adaptedActionExceptionType, typeof(Type)));
        return Expression.Lambda(delegateType, call, reqParam).Compile();
    }

    private static string? InvokeBridgeRoute(BridgeRoute route, object? requestObj)
    {
        string arg = ExtractRouteArgument(requestObj, route.Path);
        return route.Handler?.Invoke(arg);
    }

    private static string? InvokeBridgeAction(
        BridgeAction action,
        object? requestObj,
        Type? adaptedActionExceptionType)
    {
        BridgeActionContext ctx = ExtractActionContext(requestObj, action.Path);
        try
        {
            return action.Handler?.Invoke(ctx);
        }
        catch (BridgeActionException ex)
        {
            Exception? translated = TryCreateAdaptedActionException(adaptedActionExceptionType, ex.Message, ex.StatusCode);
            if (translated != null)
                throw translated;
            throw;
        }
    }

    private static string ExtractRouteArgument(object? requestObj, string fallbackPath)
    {
        if (requestObj == null)
            return fallbackPath ?? "";
        if (requestObj is string s)
            return s;

        string? query = ReadStringProperty(requestObj, "Query")
                        ?? ReadStringProperty(requestObj, "QueryString")
                        ?? ReadStringProperty(requestObj, "RawQuery");
        if (!string.IsNullOrEmpty(query))
            return query!;

        string? path = ReadStringProperty(requestObj, "Path");
        return !string.IsNullOrEmpty(path) ? path! : (fallbackPath ?? "");
    }

    private static BridgeActionContext ExtractActionContext(object? requestObj, string fallbackPath)
    {
        if (requestObj is BridgeActionContext direct)
            return direct;

        var ctx = new BridgeActionContext
        {
            Path = fallbackPath ?? "",
            RawBody = "{}",
        };

        if (requestObj == null)
            return ctx;

        ctx.PluginId = ReadStringProperty(requestObj, "PluginId") ?? "";
        ctx.Path = ReadStringProperty(requestObj, "Path") ?? ctx.Path;

        // 兼容 SLDataAPI 的 AdaptedActionRequest（Actor / BodyJson / Transport）及扩展上下文属性
        ctx.CallerName = ReadStringProperty(requestObj, "CallerName")
                         ?? ReadStringProperty(requestObj, "Actor")
                         ?? "";
        ctx.Role = ReadStringProperty(requestObj, "Role") ?? "";
        ctx.KeyFingerprint = ReadStringProperty(requestObj, "KeyFingerprint") ?? "";

        string? body = ReadStringProperty(requestObj, "RawBody")
                       ?? ReadStringProperty(requestObj, "BodyJson")
                       ?? ReadStringProperty(requestObj, "Body");
        ctx.RawBody = string.IsNullOrWhiteSpace(body) ? "{}" : body!;

        ctx.RemoteIp = ReadStringProperty(requestObj, "RemoteIp") ?? "";
        ctx.Transport = ReadStringProperty(requestObj, "Transport") ?? "";
        return ctx;
    }

    private static Exception? TryCreateAdaptedActionException(Type? exceptionType, string message, int statusCode)
    {
        if (exceptionType == null)
            return null;

        try
        {
            ConstructorInfo? ctor2 = exceptionType.GetConstructor(new[] { typeof(string), typeof(int) });
            if (ctor2 != null)
                return ctor2.Invoke(new object[] { message, statusCode }) as Exception;

            ConstructorInfo? ctor1 = exceptionType.GetConstructor(new[] { typeof(string) });
            if (ctor1 != null)
                return ctor1.Invoke(new object[] { message }) as Exception;
        }
        catch
        {
            // 构造失败则回退抛出原始 BridgeActionException
        }
        return null;
    }

    private static string? ReadStringProperty(object obj, string propertyName)
    {
        PropertyInfo? prop = obj.GetType().GetProperty(propertyName, BindingFlags.Public | BindingFlags.Instance);
        if (prop == null || !prop.CanRead || prop.GetIndexParameters().Length != 0)
            return null;

        try
        {
            return prop.GetValue(obj, null)?.ToString();
        }
        catch
        {
            return null;
        }
    }

    private static Type? ExtractEnumerableElementType(Type type)
    {
        if (type == typeof(string) || !typeof(IEnumerable).IsAssignableFrom(type))
            return null;

        if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(IEnumerable<>))
            return type.GetGenericArguments()[0];

        foreach (Type iface in type.GetInterfaces())
        {
            if (iface.IsGenericType && iface.GetGenericTypeDefinition() == typeof(IEnumerable<>))
                return iface.GetGenericArguments()[0];
        }
        return null;
    }

    private static string? SafeAssemblyName(Assembly asm)
    {
        try { return asm.GetName().Name; }
        catch { return null; }
    }

    private static Type? TryGetTypeSafe(Assembly asm, string fullName)
    {
        try { return asm.GetType(fullName, throwOnError: false); }
        catch { return null; }
    }

    private static Exception Unwrap(Exception ex) =>
        ex is TargetInvocationException tie && tie.InnerException != null ? tie.InnerException : ex;
}
