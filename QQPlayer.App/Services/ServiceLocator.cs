namespace QQPlayer.App.Services;

/// <summary>Minimal composition root: singleton factories by service type.</summary>
public sealed class ServiceLocator
{
    private readonly Dictionary<Type, Func<object>> _factories = new();
    private readonly Dictionary<Type, object> _singletons = new();

    public void Register<TService>(Func<TService> factory, bool singleton = true) where TService : class
    {
        _factories[typeof(TService)] = () => factory()!;
        if (singleton)
        {
            var instance = factory();
            _singletons[typeof(TService)] = instance;
            _factories[typeof(TService)] = () => instance;
        }
    }

    public TService Resolve<TService>() where TService : class
    {
        if (_singletons.TryGetValue(typeof(TService), out var cached)) return (TService)cached;
        if (_factories.TryGetValue(typeof(TService), out var factory)) return (TService)factory();
        throw new InvalidOperationException($"Service {typeof(TService).Name} is not registered");
    }
}
