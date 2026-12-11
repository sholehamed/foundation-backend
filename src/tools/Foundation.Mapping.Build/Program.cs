using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using System.Text;

namespace Foundation.Mapping.Build;

internal static class Program
{
    private const string ContractNamespace = "Application.SharedKernel.Abstractions.Mapping";
    private const string Attributes = "global::Riok.Mapperly.Abstractions.";
    private static readonly SymbolDisplayFormat TypeFormat =
        SymbolDisplayFormat.FullyQualifiedFormat.WithMiscellaneousOptions(
            SymbolDisplayFormat.FullyQualifiedFormat.MiscellaneousOptions |
            SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier);

    private sealed record CustomMember(string Name, string? Path, string? Parameter,
        string? Expression, string? ReturnType, bool Ignore);

    private static int Main(string[] args)
    {
        try
        {
            if (args.Length != 4)
                throw new InvalidOperationException("Expected source, reference, define and output paths.");

            var sourcePaths = ReadLines(args[0]);
            var referencePaths = ReadLines(args[1]);
            var symbols = ReadLines(args[2]).SelectMany(x => x.Split(';', StringSplitOptions.RemoveEmptyEntries));
            var parseOptions = new CSharpParseOptions(LanguageVersion.Preview, preprocessorSymbols: symbols);
            var trees = sourcePaths.Select(path =>
                CSharpSyntaxTree.ParseText(File.ReadAllText(path), parseOptions, path, Encoding.UTF8)).ToArray();
            var compilation = CSharpCompilation.Create("Foundation.Mapping.DeclarationAnalysis", trees,
                referencePaths.Select(path => MetadataReference.CreateFromFile(path)),
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary,
                    nullableContextOptions: NullableContextOptions.Enable));

            var declarations = new Dictionary<string, string>(StringComparer.Ordinal);
            var pairs = new HashSet<string>(StringComparer.Ordinal);
            var visited = new HashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default);
            foreach (var tree in trees)
            {
                var root = (CompilationUnitSyntax)tree.GetRoot();
                var model = compilation.GetSemanticModel(tree);
                foreach (var syntax in root.DescendantNodes().OfType<TypeDeclarationSyntax>())
                {
                    if (model.GetDeclaredSymbol(syntax) is not INamedTypeSymbol type ||
                        type.IsAbstract || !visited.Add(type))
                        continue;

                    var interfaces = type.AllInterfaces.Where(x => IsContract(x, "IMapFrom", 1)).ToArray();
                    if (interfaces.Length == 0) continue;
                    if (interfaces.Length != 1 || type.IsGenericType)
                        throw Error(syntax, "A concrete mapping declaration must specify exactly one closed IMapFrom<T> pair.");

                    var other = interfaces[0].TypeArguments[0];
                    if (other.TypeKind == TypeKind.Error)
                        throw Error(syntax, "Could not resolve mapping type.");

                    var write = BaseTypes(type).Any(x => IsContract(x, "MapTo", 1));
                    var source = write ? (ITypeSymbol)type : other;
                    var target = write ? other : type;
                    var pair = $"{TypeName(source)} -> {TypeName(target)}";
                    if (!pairs.Add(pair)) throw Error(syntax, $"Duplicate mapping pair: {pair}");

                    var custom = ReadConfiguration(compilation, type, source, target, syntax);
                    var name = "__FoundationMapper_" + StableId(pair);
                    var declaration = Render(name, root, syntax, type, source, target, write, custom);
                    declarations.Add(name + ".g.cs", declaration);
                }
            }

            Directory.CreateDirectory(args[3]);
            foreach (var file in Directory.EnumerateFiles(args[3], "__FoundationMapper_*.g.cs"))
                if (!declarations.ContainsKey(Path.GetFileName(file))) File.Delete(file);

            foreach (var (name, content) in declarations.OrderBy(x => x.Key, StringComparer.Ordinal))
            {
                var path = Path.Combine(args[3], name);
                if (!File.Exists(path) || File.ReadAllText(path) != content)
                    File.WriteAllText(path, content, new UTF8Encoding(false));
            }

            Console.WriteLine($"Foundation mapping: generated {declarations.Count} Mapperly declaration(s).");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("Foundation mapping generation failed: " + ex.Message);
            return 1;
        }
    }

    private static string[] ReadLines(string path) => File.ReadAllLines(path)
        .Select(x => x.Trim()).Where(x => x.Length != 0).Distinct(StringComparer.Ordinal).ToArray();

    private static bool IsContract(INamedTypeSymbol type, string name, int arity)
        => type.Name == name && type.Arity == arity &&
           type.ContainingNamespace.ToDisplayString() == ContractNamespace;

    private static IEnumerable<INamedTypeSymbol> BaseTypes(INamedTypeSymbol type)
    {
        for (var item = type.BaseType; item is not null; item = item.BaseType) yield return item;
    }

    private static string TypeName(ITypeSymbol type) => type.ToDisplayString(TypeFormat);

    private static string StableId(string value)
        => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..20];

    private static Exception Error(SyntaxNode syntax, string message)
    {
        var loc = syntax.GetLocation().GetLineSpan();
        return new InvalidOperationException($"{loc.Path}({loc.StartLinePosition.Line + 1}): {message}");
    }

    private static IReadOnlyList<CustomMember> ReadConfiguration(
        CSharpCompilation compilation, INamedTypeSymbol owner, ITypeSymbol source, ITypeSymbol target,
        TypeDeclarationSyntax declaration)
    {
        var methods = owner.GetMembers().OfType<IMethodSymbol>()
            .Where(x => x.Name == "Mapping" && x.Parameters.Length == 1 &&
                        x.Parameters[0].Type is INamedTypeSymbol p && IsContract(p, "Profile", 0))
            .ToArray();

        if (methods.Length == 0)
        {
            // The marker/base-record convention requires no method.
            // Do not silently drop an inherited custom profile.
            foreach (var parent in BaseTypes(owner))
            {
                if (IsContract(parent, "MapFrom", 1) || IsContract(parent, "MapTo", 1)) break;
                if (parent.GetMembers("Mapping").OfType<IMethodSymbol>().Any())
                    throw Error(declaration, "Inherited custom Mapping(Profile) requires an explicit declaration on the concrete type.");
            }
            return [];
        }

        if (methods.Length != 1 || methods[0].DeclaringSyntaxReferences.SingleOrDefault()?.GetSyntax() is not MethodDeclarationSyntax method)
            throw Error(declaration, "Expected one source-defined Mapping(Profile) method.");

        var model = compilation.GetSemanticModel(method.SyntaxTree);
        var expression = method.ExpressionBody?.Expression;
        if (expression is null && method.Body?.Statements is { Count: 1 } statements &&
            statements[0] is ExpressionStatementSyntax statement)
            expression = statement.Expression;

        if (expression is not InvocationExpressionSyntax invocation)
            throw Error(method, "Mapping(Profile) must be a single CreateMap/ForMember chain or base.Mapping(profile).");

        if (invocation.Expression is MemberAccessExpressionSyntax { Expression: BaseExpressionSyntax } callBase &&
            callBase.Name.Identifier.ValueText == "Mapping" &&
            invocation.ArgumentList.Arguments.Count == 1)
            return [];

        var members = new List<CustomMember>();
        while (invocation.Expression is MemberAccessExpressionSyntax access &&
               access.Name.Identifier.ValueText == "ForMember")
        {
            var args = invocation.ArgumentList.Arguments;
            if (args.Count != 2 || args[0].Expression is not LambdaExpressionSyntax destination ||
                args[1].Expression is not LambdaExpressionSyntax configure)
                throw Error(invocation, "ForMember requires a member selector and a MapFrom/Ignore lambda.");

            var targetPath = MemberPath(Body(destination), Parameter(destination));
            if (targetPath is null || targetPath.Contains('.'))
                throw Error(destination, "ForMember must select a direct destination property.");

            var targetProperty = Properties(target).FirstOrDefault(x => x.Name == targetPath);
            if (targetProperty is null)
                throw Error(destination, $"Unknown destination property {targetPath}.");

            if (Body(configure) is not InvocationExpressionSyntax setting ||
                setting.Expression is not MemberAccessExpressionSyntax option ||
                option.Expression is not IdentifierNameSyntax optionParameter ||
                optionParameter.Identifier.ValueText != Parameter(configure))
                throw Error(configure, "Use a single opt.MapFrom(...) or opt.Ignore() expression.");

            if (option.Name.Identifier.ValueText == "Ignore" && setting.ArgumentList.Arguments.Count == 0)
                members.Add(new(targetPath, null, null, null, null, true));
            else if (option.Name.Identifier.ValueText == "MapFrom" &&
                     setting.ArgumentList.Arguments.Count == 1 &&
                     setting.ArgumentList.Arguments[0].Expression is LambdaExpressionSyntax value)
            {
                var body = Body(value);
                var parameter = Parameter(value);
                var path = MemberPath(body, parameter);
                if (path is not null)
                    members.Add(new(targetPath, path, null, null, null, false));
                else
                {
                    var valueType = model.GetTypeInfo(body).Type;
                    if (valueType is null || valueType.TypeKind == TypeKind.Error)
                        throw Error(body, $"Cannot resolve the custom mapping expression for {targetPath}.");

                    var valueExpression = body.NormalizeWhitespace().ToFullString();
                    if (!compilation.ClassifyConversion(valueType, targetProperty.Type).IsImplicit)
                    {
                        // AutoMapper materialized enumerable member mappings into the collection.
                        // Preserve that conversion explicitly, without materializing the root query.
                        var listType = compilation.GetTypeByMetadataName("System.Collections.Generic.List`1");
                        var enumerable = valueType is INamedTypeSymbol named
                            ? named.AllInterfaces.Append(named).FirstOrDefault(x =>
                                x.OriginalDefinition.SpecialType == SpecialType.System_Collections_Generic_IEnumerable_T)
                            : null;
                        if (listType is null || enumerable is null ||
                            !compilation.ClassifyConversion(listType.Construct(enumerable.TypeArguments[0]), targetProperty.Type).IsImplicit)
                            throw Error(body, $"Unsupported custom member conversion for {targetPath}.");
                        valueExpression = $"global::System.Linq.Enumerable.ToList({valueExpression})";
                    }

                    members.Add(new(targetPath, null, ParameterToken(value), valueExpression,
                        TypeName(targetProperty.Type), false));
                }
            }
            else throw Error(setting, "Only MapFrom and Ignore are supported by the compatibility declaration generator.");

            invocation = access.Expression as InvocationExpressionSyntax
                ?? throw Error(access, "ForMember must follow CreateMap.");
        }

        if (invocation.Expression is not MemberAccessExpressionSyntax
            {
                Name: GenericNameSyntax { Identifier.ValueText: "CreateMap" } generic,
                Expression: IdentifierNameSyntax profileParameter
            } ||
            profileParameter.Identifier.ValueText != methods[0].Parameters[0].Name ||
            generic.TypeArgumentList.Arguments.Count != 2 || invocation.ArgumentList.Arguments.Count != 0 ||
            !SymbolEqualityComparer.Default.Equals(model.GetTypeInfo(generic.TypeArgumentList.Arguments[0]).Type, source) ||
            !SymbolEqualityComparer.Default.Equals(model.GetTypeInfo(generic.TypeArgumentList.Arguments[1]).Type, target))
            throw Error(invocation, "CreateMap<TSource,TTarget>() must match the IMapFrom/MapTo declaration.");

        if (members.Select(x => x.Name).Distinct(StringComparer.Ordinal).Count() != members.Count)
            throw Error(method, "A destination member is configured more than once.");
        members.Reverse();
        return members;
    }

    private static ExpressionSyntax Body(LambdaExpressionSyntax lambda)
        => lambda.Body as ExpressionSyntax ?? throw Error(lambda, "A mapping lambda must have an expression body.");

    private static SyntaxToken LambdaParameter(LambdaExpressionSyntax lambda) => lambda switch
    {
        SimpleLambdaExpressionSyntax simple => simple.Parameter.Identifier,
        ParenthesizedLambdaExpressionSyntax parenthesized when parenthesized.ParameterList.Parameters.Count == 1
            => parenthesized.ParameterList.Parameters[0].Identifier,
        _ => throw Error(lambda, "A mapping lambda must have exactly one parameter.")
    };

    private static string Parameter(LambdaExpressionSyntax lambda) => LambdaParameter(lambda).ValueText;
    private static string ParameterToken(LambdaExpressionSyntax lambda) => LambdaParameter(lambda).Text;

    private static string? MemberPath(ExpressionSyntax node, string parameter)
    {
        var parts = new Stack<string>();
        while (true)
        {
            if (node is PostfixUnaryExpressionSyntax suppress && suppress.IsKind(SyntaxKind.SuppressNullableWarningExpression))
            {
                node = suppress.Operand;
                continue;
            }

            if (node is MemberAccessExpressionSyntax member && member.Name is IdentifierNameSyntax)
            {
                parts.Push(member.Name.Identifier.ValueText);
                node = member.Expression;
                continue;
            }

            return node is IdentifierNameSyntax identifier && identifier.Identifier.ValueText == parameter && parts.Count > 0
                ? string.Join(".", parts) : null;
        }
    }

    private static IEnumerable<IPropertySymbol> Properties(ITypeSymbol type)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var current = type as INamedTypeSymbol; current is not null; current = current.BaseType)
            foreach (var property in current.GetMembers().OfType<IPropertySymbol>())
                if (!property.IsStatic && !property.IsIndexer && property.DeclaredAccessibility == Accessibility.Public &&
                    seen.Add(property.Name))
                    yield return property;
    }

    private static string Quote(string value) => Microsoft.CodeAnalysis.CSharp.SymbolDisplay.FormatLiteral(value, true);

    private static string Render(string name, CompilationUnitSyntax root, TypeDeclarationSyntax syntax,
        INamedTypeSymbol owner, ITypeSymbol source, ITypeSymbol target, bool write,
        IReadOnlyList<CustomMember> members)
    {
        var sb = new StringBuilder();
        sb.AppendLine("// <auto-generated/>");
        sb.AppendLine("#nullable enable");
        foreach (var u in root.Usings.Where(x => x.GlobalKeyword.IsKind(SyntaxKind.None)))
            sb.AppendLine(u.NormalizeWhitespace().ToFullString());

        var ns = owner.ContainingNamespace.IsGlobalNamespace ? null : owner.ContainingNamespace.ToDisplayString();
        var registration = "global::" + (ns is null ? "" : ns + ".") + name + "_Registration";
        sb.AppendLine($"[assembly: global::{ContractNamespace}.FoundationMappingRegistrationAttribute(typeof({registration}))]");
        if (ns is not null)
        {
            sb.AppendLine($"namespace {ns}");
            sb.AppendLine("{");
            foreach (var u in syntax.Ancestors().OfType<BaseNamespaceDeclarationSyntax>().Reverse().SelectMany(x => x.Usings))
                sb.AppendLine(u.NormalizeWhitespace().ToFullString());
        }

        // All generated mappings have typed methods and delegate registrations.
        // On writes, do not allow flattening from request data to unrelated entity fields.
        var sourceNames = Properties(source).Where(x => x.GetMethod?.DeclaredAccessibility == Accessibility.Public)
            .Select(x => x.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var explicitNames = members.Select(x => x.Name).ToHashSet(StringComparer.Ordinal);
        var writeIgnores = write ? Properties(target)
            .Where(x => x.SetMethod?.DeclaredAccessibility == Accessibility.Public &&
                        !sourceNames.Contains(x.Name) && !explicitNames.Contains(x.Name))
            .Select(x => x.Name).Order(StringComparer.Ordinal).ToArray() : Array.Empty<string>();

        var mapperStrategy = write ? "None" : "Target";
        sb.AppendLine($"[{Attributes}Mapper(RequiredMappingStrategy = {Attributes}RequiredMappingStrategy.{mapperStrategy}, PropertyNameMappingStrategy = {Attributes}PropertyNameMappingStrategy.CaseInsensitive, AutoUserMappings = false, PreferParameterlessConstructors = true, ThrowOnPropertyMappingNullMismatch = false)]");
        sb.AppendLine($"internal static partial class {name}");
        sb.AppendLine("{");

        void AddAttributes(bool update)
        {
            foreach (var ignore in writeIgnores)
                sb.AppendLine($"    [{Attributes}MapperIgnoreTarget({Quote(ignore)})]");
            foreach (var member in members)
            {
                if (member.Ignore)
                    sb.AppendLine($"    [{Attributes}MapperIgnoreTarget({Quote(member.Name)})]");
                else if (member.Path is not null)
                    sb.AppendLine($"    [{Attributes}MapProperty({Quote(member.Path)}, {Quote(member.Name)})]");
                else
                    sb.AppendLine($"    [{Attributes}MapPropertyFromSource({Quote(member.Name)}, Use = nameof(Custom_{member.Name}))]");
            }
            // Existing tracked entity identity must never be replaced by an update.
            if (update && sourceNames.Contains("Id") && !explicitNames.Contains("Id") &&
                Properties(target).Any(x => x.Name == "Id" && x.SetMethod?.DeclaredAccessibility == Accessibility.Public))
                sb.AppendLine($"    [{Attributes}MapperIgnoreTarget(\"Id\")]");
        }

        var s = TypeName(source);
        var t = TypeName(target);
        AddAttributes(false);
        sb.AppendLine($"    internal static partial {t} Map({s} source);");

        if (write)
        {
            AddAttributes(true);
            sb.AppendLine($"    internal static partial void Update({s} source, {t} target);");
        }
        else
            sb.AppendLine($"    internal static partial global::System.Linq.IQueryable<{t}> Project(global::System.Linq.IQueryable<{s}> source);");

        foreach (var member in members.Where(x => !x.Ignore && x.Path is null))
            sb.AppendLine($"    private static {member.ReturnType} Custom_{member.Name}({s} {member.Parameter}) => {member.Expression};");

        sb.AppendLine("}");
        sb.AppendLine($"internal sealed class {name}_Registration : global::{ContractNamespace}.IMappingRegistration");
        sb.AppendLine("{");
        sb.AppendLine($"    public {name}_Registration() {{ }}");
        sb.AppendLine($"    public void Register(global::{ContractNamespace}.MappingRegistry registry)");
        sb.AppendLine("    {");
        sb.AppendLine($"        registry.Register<{s}, {t}>({name}.Map);");
        if (write)
            sb.AppendLine($"        registry.RegisterUpdate<{s}, {t}>({name}.Update);");
        else
            sb.AppendLine($"        registry.RegisterProjection<{s}, {t}>({name}.Project);");
        sb.AppendLine("    }");
        sb.AppendLine("}");
        if (ns is not null) sb.AppendLine("}");
        return sb.ToString();
    }
}
