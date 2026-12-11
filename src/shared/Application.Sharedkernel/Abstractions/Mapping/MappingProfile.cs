using System.Linq.Expressions;

namespace Application.SharedKernel.Abstractions.Mapping;

/// <summary>
/// Source-compatible declaration DSL. Foundation.Mapping.Build reads these
/// declarations before Mapperly runs. It is not a runtime mapping engine.
/// </summary>
public class Profile
{
    private readonly Dictionary<(Type Source, Type Target), MappingDeclaration> _maps = new();
    public IReadOnlyCollection<MappingDeclaration> Declarations => _maps.Values;

    public void CreateMap(Type source, Type target) => Add(source, target);

    public MappingExpression<TSource, TTarget> CreateMap<TSource, TTarget>()
        => new(Add(typeof(TSource), typeof(TTarget)));

    private MappingDeclaration Add(Type source, Type target)
    {
        var key = (source, target);
        if (_maps.TryGetValue(key, out var existing)) return existing;
        var declaration = new MappingDeclaration(source, target);
        _maps.Add(key, declaration);
        return declaration;
    }
}

public sealed class MappingDeclaration(Type source, Type target)
{
    public Type Source { get; } = source;
    public Type Target { get; } = target;
    internal Dictionary<string, MemberDeclaration> Members { get; } = new();
}

internal sealed record MemberDeclaration(bool Ignored, LambdaExpression? Expression);

public sealed class MappingExpression<TSource, TTarget>
{
    private readonly MappingDeclaration _declaration;
    internal MappingExpression(MappingDeclaration declaration) => _declaration = declaration;

    public MappingExpression<TSource, TTarget> ForMember<TMember>(
        Expression<Func<TTarget, TMember>> target,
        Action<MemberOptions<TSource>> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        var body = target.Body is UnaryExpression { NodeType: ExpressionType.Convert } convert
            ? convert.Operand : target.Body;
        if (body is not MemberExpression member || member.Expression != target.Parameters[0])
            throw new NotSupportedException("ForMember requires a direct destination member.");
        var options = new MemberOptions<TSource>();
        configure(options);
        _declaration.Members.Add(member.Member.Name, options.GetDeclaration());
        return this;
    }
}

public sealed class MemberOptions<TSource>
{
    private MemberDeclaration? _declaration;

    public void MapFrom<TValue>(Expression<Func<TSource, TValue>> expression)
        => _declaration = new(false, expression ?? throw new ArgumentNullException(nameof(expression)));

    public void Ignore() => _declaration = new(true, null);

    internal MemberDeclaration GetDeclaration()
        => _declaration ?? throw new InvalidOperationException("ForMember must specify MapFrom or Ignore.");
}

/// <summary>Retained as the module registration marker for AddCustomCqrs&lt;TProfile&gt;.</summary>
public class MappingProfile : Profile { }
