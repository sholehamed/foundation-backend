using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using System.Reflection;

namespace Application.SharedKernel.Abstractions.Mapping;

public interface IObjectMapper
{
    TTarget Map<TTarget>(object source);
    TTarget Map<TSource, TTarget>(TSource source);
    IReadOnlyList<TTarget> MapList<TTarget>(IEnumerable<object> source);
    TTarget Map<TSource, TTarget>(TSource source, TTarget target);
    IQueryable<TTarget> ProjectTo<TSource, TTarget>(IQueryable<TSource> source);
}

// Preserve the existing handler and IQueryable extension signatures.
public interface IConfigurationProvider
{
    IQueryable<TTarget> ProjectTo<TTarget>(IQueryable source);
}

public interface IMapper : IObjectMapper
{
    IConfigurationProvider ConfigurationProvider { get; }
}

public interface IMappingRegistration
{
    void Register(MappingRegistry registry);
}

[AttributeUsage(AttributeTargets.Assembly, AllowMultiple = true)]
public sealed class FoundationMappingRegistrationAttribute(Type registrationType) : Attribute
{
    public Type RegistrationType { get; } = registrationType;
}

/// <summary>Registration occurs once before the singleton is published.</summary>
public sealed class MappingRegistry : IMapper, IConfigurationProvider
{
    private readonly Dictionary<(Type, Type), Func<object, object?>> _maps = new();
    private readonly Dictionary<(Type, Type), Action<object, object>> _updates = new();
    private readonly Dictionary<(Type, Type), Func<IQueryable, IQueryable>> _projections = new();
    private bool _sealed;

    public IConfigurationProvider ConfigurationProvider => this;

    public void Register<TSource, TTarget>(Func<TSource, TTarget> map)
    {
        EnsureMutable();
        ArgumentNullException.ThrowIfNull(map);
        _maps.Add((typeof(TSource), typeof(TTarget)), source => map((TSource)source));
    }

    public void RegisterUpdate<TSource, TTarget>(Action<TSource, TTarget> map)
    {
        EnsureMutable();
        ArgumentNullException.ThrowIfNull(map);
        _updates.Add((typeof(TSource), typeof(TTarget)), (source, target) => map((TSource)source, (TTarget)target));
    }

    public void RegisterProjection<TSource, TTarget>(Func<IQueryable<TSource>, IQueryable<TTarget>> project)
    {
        EnsureMutable();
        ArgumentNullException.ThrowIfNull(project);
        _projections.Add((typeof(TSource), typeof(TTarget)), source => project((IQueryable<TSource>)source));
    }

    internal void Seal() => _sealed = true;
    private void EnsureMutable()
    {
        if (_sealed) throw new InvalidOperationException("Mapping registrations are immutable after initialization.");
    }

    public TTarget Map<TTarget>(object source)
    {
        ArgumentNullException.ThrowIfNull(source);
        return (TTarget)Resolve(_maps, source.GetType(), typeof(TTarget), "Mapping")(source)!;
    }

    public TTarget Map<TSource, TTarget>(TSource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        return (TTarget)Resolve(_maps, typeof(TSource), typeof(TTarget), "Mapping", source.GetType())(source)!;
    }

    public TTarget Map<TSource, TTarget>(TSource source, TTarget target)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(target);
        Resolve(_updates, typeof(TSource), typeof(TTarget), "Existing target mapping", source.GetType())(source, target);
        return target;
    }

    public IReadOnlyList<TTarget> MapList<TTarget>(IEnumerable<object> source)
    {
        ArgumentNullException.ThrowIfNull(source);
        return source.Select(Map<TTarget>).ToList();
    }

    public IQueryable<TTarget> ProjectTo<TSource, TTarget>(IQueryable<TSource> source)
        => ProjectTo<TTarget>(source);

    public IQueryable<TTarget> ProjectTo<TTarget>(IQueryable source)
    {
        ArgumentNullException.ThrowIfNull(source);
        // Keep the provider/expression tree; never materialize or AsEnumerable.
        return (IQueryable<TTarget>)Resolve(_projections, source.ElementType, typeof(TTarget), "Projection")(source);
    }

    private static TValue Resolve<TValue>(Dictionary<(Type, Type), TValue> entries,
        Type source, Type target, string operation, Type? runtimeSource = null)
    {
        if (entries.TryGetValue((source, target), out var value)) return value;
        if (runtimeSource is not null && entries.TryGetValue((runtimeSource, target), out value)) return value;
        // Handle EF proxies / derived sources without guessing between ambiguous registrations.
        var actual = runtimeSource ?? source;
        var candidates = entries.Where(x => x.Key.Item2 == target && x.Key.Item1.IsAssignableFrom(actual)).ToArray();
        if (candidates.Length == 1) return candidates[0].Value;
        throw new InvalidOperationException($"{operation} {(candidates.Length == 0 ? "not registered" : "ambiguous")}: {actual.FullName} -> {target.FullName}");
    }
}

public static class FoundationMappingServiceCollectionExtensions
{
    public static IServiceCollection AddFoundationMapping(this IServiceCollection services, params Assembly[] assemblies)
    {
        foreach (var assembly in assemblies.Distinct())
        {
            foreach (var attribute in assembly.GetCustomAttributes<FoundationMappingRegistrationAttribute>())
            {
                if (!typeof(IMappingRegistration).IsAssignableFrom(attribute.RegistrationType))
                    throw new InvalidOperationException($"Invalid generated mapping registration: {attribute.RegistrationType}");
                services.TryAddEnumerable(ServiceDescriptor.Singleton(typeof(IMappingRegistration), attribute.RegistrationType));
            }
        }

        services.TryAddSingleton<MappingRegistry>(provider =>
        {
            var registry = new MappingRegistry();
            foreach (var registration in provider.GetServices<IMappingRegistration>())
                registration.Register(registry);
            registry.Seal();
            return registry;
        });
        services.TryAddSingleton<IMapper>(provider => provider.GetRequiredService<MappingRegistry>());
        services.TryAddSingleton<IObjectMapper>(provider => provider.GetRequiredService<IMapper>());
        services.TryAddSingleton<IConfigurationProvider>(provider => provider.GetRequiredService<MappingRegistry>());
        return services;
    }

    public static IQueryable<TTarget> ProjectTo<TTarget>(this IQueryable source, IConfigurationProvider configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        return configuration.ProjectTo<TTarget>(source);
    }
}
