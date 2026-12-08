namespace QQPlayer.App.Services;

/// <summary>Minimal composition root: singleton factories by service type.</summary>
public sealed class ServiceLocator
{
    private readonly object _gate = new();
    private readonly Dictionary<Type, Func<object>> _factories = new();
    private readonly Dictionary<Type, object> _singletons = new();
    private readonly Dictionary<Type, Lazy<object>> _lazySingletons = new();

    public void Register<TService>(Func<TService> factory, bool singleton = true) where TService : class
    {
        if (singleton)
        {
            var instance = factory()!;
            lock (_gate)
            {
                _singletons[typeof(TService)] = instance;
                _factories[typeof(TService)] = () => instance;
                _lazySingletons.Remove(typeof(TService));
            }
            return;
        }

        lock (_gate)
        {
            _singletons.Remove(typeof(TService));
            _lazySingletons.Remove(typeof(TService));
            _factories[typeof(TService)] = () => factory()!;
        }
    }

    public void RegisterLazy<TService>(Func<TService> factory) where TService : class
    {
        var lazy = new Lazy<object>(() => factory()!, LazyThreadSafetyMode.ExecutionAndPublication);
        lock (_gate)
        {
            _singletons.Remove(typeof(TService));
            _factories.Remove(typeof(TService));
            _lazySingletons[typeof(TService)] = lazy;
        }
    }

    public TService Resolve<TService>() where TService : class
    {
        Lazy<object>? lazy;
        Func<object>? factory;
        lock (_gate)
        {
            if (_singletons.TryGetValue(typeof(TService), out var cached))
                return (TService)cached;
            _lazySingletons.TryGetValue(typeof(TService), out lazy);
            _factories.TryGetValue(typeof(TService), out factory);
        }

        if (lazy is not null)
            return (TService)lazy.Value;
        if (factory is not null)
            return (TService)factory();

        throw new InvalidOperationException($"Service {typeof(TService).Name} is not registered");
    }

    public bool TryResolveExisting<TService>(out TService? service) where TService : class
    {
        lock (_gate)
        {
            if (_singletons.TryGetValue(typeof(TService), out var cached))
            {
                service = (TService)cached;
                return true;
            }
            if (_lazySingletons.TryGetValue(typeof(TService), out var lazy) && lazy.IsValueCreated)
            {
                service = (TService)lazy.Value;
                return true;
            }
        }
        service = null;
        return false;
    }
}
