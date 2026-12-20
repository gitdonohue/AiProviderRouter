using System.Security.Cryptography;
using System.Text;
using Wasmtime;
using Wasmtime.Components;

namespace AiProviderRouter.Core.Plugins;

/// <summary>Resource limits applied to every Wasmtime store and hook invocation.</summary>
public sealed class PluginRuntimeLimits
{
    public long FuelPerHook { get; set; } = 500_000_000;
    public int HookTimeoutMs { get; set; } = 2_000;
    public long MaxMemoryBytes { get; set; } = 64L * 1024 * 1024;
    public uint MaxTableElements { get; set; } = 100_000;
    public long MaxInstances { get; set; } = 16;
    public long MaxTables { get; set; } = 16;
    public long MaxMemories { get; set; } = 4;
    public int MaxBodyBytes { get; set; } = 16 * 1024 * 1024;
    public int MaxHeaderCount { get; set; } = 200;
    public int MaxHeaderValueBytes { get; set; } = 32 * 1024;
    public int MaxHeaderBytes { get; set; } = 128 * 1024;

    public PluginRuntimeLimits Clone() => (PluginRuntimeLimits)MemberwiseClone();
}

/// <summary>
/// One instantiated WIT component. The store is serialized by a semaphore because Wasmtime stores
/// are not thread-safe. After a trap or timeout the runtime is quarantined until the plugin is
/// reloaded, updated or the app restarts.
/// </summary>
public sealed class PluginRuntime : IDisposable
{
    private const string HostInterfaceName = "aiproviderrouter:plugins/host@0.1.0";
    private const string ConfigInterfaceName = "aiproviderrouter:plugins/config@0.1.0";
    private const string TransformInterfaceName = "aiproviderrouter:plugins/transform@0.1.0";
    private const string ProviderInterfaceName = "aiproviderrouter:plugins/provider@0.1.0";

    private readonly PluginRuntimeLimits _limits;
    private readonly PluginLogStore _logs;
    private readonly Dictionary<string, string> _configuration;
    private readonly Engine _engine;
    private readonly Component _component;
    private readonly Store _store;
    private readonly ComponentLinker _linker;
    private readonly ComponentInstance _instance;
    private readonly ComponentFunction? _transform;
    private readonly ComponentFunction? _flush;
    private readonly ComponentFunction? _providerPresets;
    private readonly SemaphoreSlim _callGate = new(1, 1);
    private readonly object _lifecycleGate = new();
    private readonly Timer _epochTimer;
    private long _activeDeadlineTicks;
    private string _activeRequestId = string.Empty;
    private string _activeHook = string.Empty;
    private string? _faultReason;
    private int _leaseCount;
    private bool _retired;
    private bool _disposed;

    public PluginRuntime(
        string id,
        string name,
        string version,
        PluginManifest manifest,
        byte[] componentBytes,
        PluginRuntimeLimits limits,
        PluginLogStore logs,
        IReadOnlyDictionary<string, string>? configuration = null)
    {
        Id = id;
        Name = name;
        Version = version;
        Manifest = manifest.Clone();
        _limits = limits.Clone();
        _logs = logs;
        _configuration = configuration is null
            ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            : configuration.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase);

        try
        {
            PluginPackageReader.ValidateComponentHeader(componentBytes);
            var config = new Config()
                .WithComponentModel(true)
                .WithFuelConsumption(true)
                .WithEpochInterruption(true)
                .WithDebugInfo(false)
                .WithMaximumStackSize(1024 * 1024);
            _engine = new Engine(config);
            _component = Component.FromBytes(_engine, componentBytes);
            _store = new Store(_engine);
            _store.SetLimits(
                memorySize: _limits.MaxMemoryBytes,
                tableElements: _limits.MaxTableElements,
                instances: _limits.MaxInstances,
                tables: _limits.MaxTables,
                memories: _limits.MaxMemories);
            _store.SetWasiConfiguration(new WasiConfiguration()
                .WithStandardOutputCallback(bytes => OnGuestOutput("info", bytes))
                .WithStandardErrorCallback(bytes => OnGuestOutput("warn", bytes)));
            _store.Fuel = (ulong)Math.Max(1, _limits.FuelPerHook);
            _store.SetEpochDeadline(1);
            _store.SetEpochDeadlineCallback(OnEpochDeadline);
            // Instantiation and Rust static initializers are not part of any plugin hook call, so
            // they get a fixed startup budget independent of the per-hook fuel limit.
            _store.Fuel = 200_000_000;

            _linker = new ComponentLinker(_engine);
            // The C# component runtime imports WASI Preview 2. Wasmtime provides the interface
            // definitions, while the store's minimal WASI configuration has no preopened
            // directories, arguments or environment and routes stdout/stderr into plugin logs.
            _linker.AddWasiPreview2();
            using (var root = _linker.Root())
            {
                using (var host = root.AddInstance(HostInterfaceName))
                {
                    host.DefineFunction("log", OnHostLog);
                    host.DefineFunction("random-u64", OnHostRandomU64);
                }

                using (var configHost = root.AddInstance(ConfigInterfaceName))
                {
                    configHost.DefineFunction("get", OnHostConfigGet);
                }
            }

            _instance = _linker.Instantiate(_store, _component);
            if (Manifest.Kind == PluginKinds.Provider)
            {
                _providerPresets = _instance.GetFunction(ProviderInterfaceName, "presets")
                    ?? throw new PluginPackageException($"Component does not export '{ProviderInterfaceName}' function 'presets'.");
                if (_providerPresets.ParameterCount != 0 || !_providerPresets.HasResult)
                {
                    throw new PluginPackageException("Component export 'presets' does not match the 0.1.0 provider-plugin WIT contract.");
                }
            }
            else
            {
                _transform = _instance.GetFunction(TransformInterfaceName, "transform")
                    ?? throw new PluginPackageException($"Component does not export '{TransformInterfaceName}' function 'transform'.");
                _flush = _instance.GetFunction(TransformInterfaceName, "flush")
                    ?? throw new PluginPackageException($"Component does not export '{TransformInterfaceName}' function 'flush'.");

                if (_transform.ParameterCount != 2 || !_transform.HasResult)
                {
                    throw new PluginPackageException("Component export 'transform' does not match the 0.1.0 WIT contract.");
                }

                if (_flush.ParameterCount != 1 || !_flush.HasResult)
                {
                    throw new PluginPackageException("Component export 'flush' does not match the 0.1.0 WIT contract.");
                }
            }

            _epochTimer = new Timer(_ => TickEpoch(), null, 20, 20);
        }
        catch
        {
            DisposeCore();
            throw;
        }
    }

    public string Id { get; }
    public string Name { get; }
    public string Version { get; }
    public PluginManifest Manifest { get; }
    public PluginRuntimeLimits Limits => _limits;
    public bool IsFaulted => Volatile.Read(ref _faultReason) is not null;
    public string? FaultReason => Volatile.Read(ref _faultReason);

    public async Task<ComponentValue> InvokeTransformAsync(
        RequestContext context,
        ComponentValue message,
        CancellationToken cancellationToken)
    {
        if (context.Hook != PluginHooks.OutgoingRequest)
        {
            cancellationToken.ThrowIfCancellationRequested();
        }

        var transform = _transform ?? throw new PluginExecutionException(
            $"Plugin '{Name}' ({Version}) is not a transform plugin.", Id, context.Hook);
        return await InvokeAsync(
            transform,
            [PluginValueCodec.BuildRequestContext(context), message],
            context.Hook,
            context.RequestId,
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<ComponentValue> InvokeFlushAsync(RequestContext context, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var flush = _flush ?? throw new PluginExecutionException(
            $"Plugin '{Name}' ({Version}) is not a transform plugin.", Id, context.Hook);
        return await InvokeAsync(
            flush,
            [PluginValueCodec.BuildRequestContext(context)],
            context.Hook,
            context.RequestId,
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<ComponentValue> InvokeProviderPresetsAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var presets = _providerPresets ?? throw new PluginExecutionException(
            $"Plugin '{Name}' ({Version}) is not a provider-catalog plugin.", Id, "provider-presets");
        return await InvokeAsync(presets, [], "provider-presets", string.Empty, cancellationToken).ConfigureAwait(false);
    }

    public PluginRuntimeLease AcquireLease()
    {
        lock (_lifecycleGate)
        {
            ThrowIfDisposed();
            if (_retired)
            {
                throw new ObjectDisposedException(nameof(PluginRuntime));
            }

            _leaseCount++;
            return new PluginRuntimeLease(this);
        }
    }

    public void Retire()
    {
        var dispose = false;
        lock (_lifecycleGate)
        {
            if (_retired)
            {
                return;
            }

            _retired = true;
            dispose = _leaseCount == 0 && !_disposed;
            if (dispose)
            {
                _disposed = true;
            }
        }

        if (dispose)
        {
            DisposeCore();
        }
    }

    internal void ReleaseLease()
    {
        var dispose = false;
        lock (_lifecycleGate)
        {
            _leaseCount = Math.Max(0, _leaseCount - 1);
            if (_retired && _leaseCount == 0 && !_disposed)
            {
                _disposed = true;
                dispose = true;
            }
        }

        if (dispose)
        {
            DisposeCore();
        }
    }

    public void Dispose()
    {
        var dispose = false;
        lock (_lifecycleGate)
        {
            if (!_disposed)
            {
                _disposed = true;
                dispose = true;
            }
        }

        if (dispose)
        {
            DisposeCore();
        }
    }

    private async Task<ComponentValue> InvokeAsync(
        ComponentFunction function,
        ComponentValue[] arguments,
        string hook,
        string requestId,
        CancellationToken cancellationToken)
    {
        await _callGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            var fault = Volatile.Read(ref _faultReason);
            if (fault is not null)
            {
                throw new PluginExecutionException(
                    $"Plugin '{Name}' ({Version}) is unavailable until it is reloaded or the app restarts: {fault}",
                    Id,
                    hook);
            }

            _activeRequestId = requestId;
            _activeHook = hook;
            Interlocked.Exchange(ref _activeDeadlineTicks, Environment.TickCount64 + Math.Max(1, _limits.HookTimeoutMs));
            try
            {
                _store.Fuel = (ulong)Math.Max(1, _limits.FuelPerHook);
                var result = await Task.Run(
                    () => function.Call(arguments)
                        ?? throw new PluginExecutionException($"Plugin '{Name}' returned no result for '{hook}'.", Id, hook),
                    CancellationToken.None).ConfigureAwait(false);
                return result;
            }
            catch (PluginExecutionException)
            {
                throw;
            }
            catch (WasmtimeException ex)
            {
                var reason = ExplainFailure(ex, hook);
                Quarantine(reason);
                throw new PluginExecutionException(reason, Id, hook, ex);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
            {
                var reason = $"Plugin '{Name}' ({Version}) failed in {hook}: {ex.Message}";
                Quarantine(reason);
                throw new PluginExecutionException(reason, Id, hook, ex);
            }
            finally
            {
                Interlocked.Exchange(ref _activeDeadlineTicks, 0);
                _activeRequestId = string.Empty;
                _activeHook = string.Empty;
            }
        }
        finally
        {
            _callGate.Release();
        }
    }

    private string ExplainFailure(WasmtimeException ex, string hook)
    {
        var detail = ex.InnerException?.Message ?? ex.Message;
        if (ex.InnerException is TimeoutException || detail.Contains("time limit", StringComparison.OrdinalIgnoreCase))
        {
            return $"Plugin '{Name}' ({Version}) exceeded the {_limits.HookTimeoutMs} ms execution time limit in {hook}.";
        }

        if (detail.Contains("fuel", StringComparison.OrdinalIgnoreCase) ||
            ex.Message.Contains("fuel", StringComparison.OrdinalIgnoreCase))
        {
            return $"Plugin '{Name}' ({Version}) exceeded its fuel budget in {hook}.";
        }

        return $"Plugin '{Name}' ({Version}) trapped in {hook}: {detail}";
    }

    private void Quarantine(string reason)
    {
        if (Interlocked.CompareExchange(ref _faultReason, reason, null) is null)
        {
            _logs.Write("error", Id, Version, _activeRequestId, _activeHook, reason);
        }
    }

    private ulong OnEpochDeadline(Store store)
    {
        var deadline = Interlocked.Read(ref _activeDeadlineTicks);
        if (deadline > 0 && Environment.TickCount64 >= deadline)
        {
            throw new TimeoutException($"Plugin '{Name}' exceeded its {_limits.HookTimeoutMs} ms execution time limit.");
        }

        return 1;
    }

    private void OnHostLog(ReadOnlySpan<ComponentValue> arguments, Span<ComponentValue> results)
    {
        if (arguments.Length < 2)
        {
            return;
        }

        try
        {
            var level = arguments[0].Kind == ComponentValueKind.Enum ? arguments[0].AsEnum() : "info";
            var message = arguments[1].Kind == ComponentValueKind.String ? arguments[1].AsString() : arguments[1].ToString() ?? string.Empty;
            _logs.Write(level, Id, Version, Volatile.Read(ref _activeRequestId), Volatile.Read(ref _activeHook), message);
        }
        catch
        {
            // Logging failures must never unwind through native frames.
        }
    }

    private void OnHostConfigGet(ReadOnlySpan<ComponentValue> arguments, Span<ComponentValue> results)
    {
        if (results.Length == 0)
        {
            return;
        }

        if (arguments.Length == 0 || arguments[0].Kind != ComponentValueKind.String)
        {
            results[0] = ComponentValue.None();
            return;
        }

        var key = arguments[0].AsString();
        results[0] = _configuration.TryGetValue(key, out var value)
            ? ComponentValue.Some(ComponentValue.String(value))
            : ComponentValue.None();
    }

    private void OnGuestOutput(string level, ReadOnlySpan<byte> bytes)
    {
        try
        {
            var text = Encoding.UTF8.GetString(bytes).Trim();
            if (text.Length > 0)
            {
                _logs.Write(level, Id, Version, Volatile.Read(ref _activeRequestId), Volatile.Read(ref _activeHook),
                    "WASI output: " + text);
            }
        }
        catch
        {
            // A logging failure must never escape into native Wasmtime frames.
        }
    }

    private static void OnHostRandomU64(ReadOnlySpan<ComponentValue> arguments, Span<ComponentValue> results)
    {
        if (results.Length > 0)
        {
            Span<byte> bytes = stackalloc byte[8];
            RandomNumberGenerator.Fill(bytes);
            results[0] = ComponentValue.U64(BitConverter.ToUInt64(bytes));
        }
    }

    private void TickEpoch()
    {
        try
        {
            _engine.IncrementEpoch();
        }
        catch
        {
            // The runtime is being disposed.
        }
    }

    private void ThrowIfDisposed()
    {
        if (_disposed)
        {
            throw new ObjectDisposedException(nameof(PluginRuntime));
        }
    }

    private void DisposeCore()
    {
        try { _epochTimer?.Dispose(); } catch { /* ignore */ }
        try { _linker?.Dispose(); } catch { /* ignore */ }
        try { _store?.Dispose(); } catch { /* ignore */ }
        try { _component?.Dispose(); } catch { /* ignore */ }
        try { _engine?.Dispose(); } catch { /* ignore */ }
    }
}

public sealed class PluginRuntimeLease : IDisposable
{
    private PluginRuntime? _runtime;

    internal PluginRuntimeLease(PluginRuntime runtime)
    {
        _runtime = runtime;
    }

    public PluginRuntime Runtime => _runtime ?? throw new ObjectDisposedException(nameof(PluginRuntimeLease));

    public void Dispose()
    {
        var runtime = Interlocked.Exchange(ref _runtime, null);
        runtime?.ReleaseLease();
    }
}

public sealed class RequestContext
{
    public string RequestId { get; init; } = string.Empty;
    public string ProviderId { get; init; } = string.Empty;
    public string Method { get; init; } = string.Empty;
    public string Path { get; init; } = string.Empty;
    public string Hook { get; init; } = PluginHooks.OutgoingRequest;
}
