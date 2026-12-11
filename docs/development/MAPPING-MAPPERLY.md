# Foundation — Mapperly compatibility migration

**Status:** implementation PR; CI and relational/HTTP acceptance pending. Do not merge until the exact PR head passes all existing gates.

## Scope and compatibility

AutoMapper's package and namespace imports are removed. Central Package Management adds stable Riok.Mapperly 4.3.1 (build-only) and Microsoft.CodeAnalysis.CSharp 5.0.0 (build tool only). No framework upgrade, frontend, database migration, endpoint, or authorization redesign is in this change.

Existing handler-facing contracts remain:

- inject the Foundation-owned IMapper (also exposed as IObjectMapper)
- mapper.Map<TTarget>(source), mapper.Map<TSource,TTarget>(source), mapper.Map(source, existing)
- IQueryable.ProjectTo<TDto>(mapper.ConfigurationProvider)
- ProjectToListAsync<TDto>(mapper.ConfigurationProvider)
- PageFilter<T,DTO>.ToPaging(query, mapper), IQueryFilter<T>, PagedList<T> and all existing filter/sort/result metadata
- existing MapFrom<T>, MapTo<T>, IMapFrom<T>, Mapping(Profile), CreateMap and ForMember(... MapFrom(...) / Ignore()) declarations

## How to add a mapping

Enable FoundationGenerateMappings in a module project once. The existing AddCustomCqrs(assembly) or AddCustomCqrs<TProfile>(assembly) automatically registers generated mappings. No per-pair registrations or manually authored Mapperly classes are necessary for the supported conventions.

    public record CustomerDto : MapFrom<Customer>
    {
        public Guid Id { get; set; }
        public string Name { get; set; } = "";
    }

    public record CustomerLookupDto : MapFrom<Customer>
    {
        public Guid Id { get; set; }
        public required string Title { get; set; }

        public override void Mapping(Profile profile)
        {
            profile.CreateMap<Customer, CustomerLookupDto>()
                .ForMember(x => x.Title, opt => opt.MapFrom(x => x.Name));
        }
    }

The Profile classes are Foundation-owned declaration contracts, not an AutoMapper runtime. The pre-compilation tool uses Roslyn's semantic model to find the marker types and the supported declarative mapping expressions. It generates typed Mapperly partial method declarations in obj (never tracked), plus assembly-local typed delegate registrations. Mapperly then generates object and IQueryable mapping implementations during the normal compile. The explicit two-stage build is necessary because two Roslyn source generators cannot consume each other's generated source during the same generator pass.

Supported custom declaration grammar: one CreateMap<TSource,TTarget>() chain with ForMember selecting a direct destination property and one expression-bodied MapFrom or Ignore configuration, or base.Mapping(profile). Simple property paths become MapProperty; computed expressions become typed user mapping methods; enumerable-to-collection conversions are explicit. Unsupported syntax, wrong type pairs and duplicate declarations fail the pre-compilation step. This is intentionally not an implementation of arbitrary runtime profiles, converters, callbacks, conditional profiles or reflection-based convention mapping. Custom mappings that cannot be translated to SQL must be deliberately written/reviewed rather than silently switching the root query to LINQ-to-Objects.

The registry is initialized once using assembly attributes; it registers typed mapping, update and projection delegates, rejects duplicate pairs and seals before DI publishes the singleton. Unknown/ambiguous type pairs fail explicitly. Writes only map direct matching request properties or explicitly configured members, and existing-target writes cannot replace the tracked identity by convention. Read projections remain IQueryable; no compiled object mapper is invoked in place of a missing projection. RMG068 is a build error because non-inlined user methods can load an entire entity in the projection.

The existing TenantResolveBySlug custom code calculation is now inline in the declaration (same formula) so that a generated projection does not need an opaque helper call.

## Explicit non-scope

- Existing PaginatedListAsync obtains a count and materializes its input query without applying Skip/Take. This known behavior is preserved deliberately in this migration; correcting page slicing should be a separately reviewed behavior change, not hidden in a library replacement.
- Generic open-ended runtime type-pair creation, AutoMapper runtime configuration APIs beyond the used declaration subset, write-command IQueryable projection and read-DTO existing-target updates are not supported. The existing call sites do not require these. Additional use cases should be declared and covered by tests.
- No claims of production readiness or green CI until the exact new PR head has been tested. The execution environment for this edit cannot run a local .NET SDK.

## Acceptance

MapperlyCompatibilityTests in the existing Identity unit test project exercises new marker-only declarations in a second assembly, automatic registration, generic object mapping, mapped lists, sealed registry, missing mappings, existing-target identity protection, actual Role/User/Tenant/Permission mappings, collection configuration, SQLite relational SQL projection and unchanged PageFilter/PagedList contract. The existing BFF foundation CI runs this project. SQL Server and real HTTP workflows remain mandatory gates for the existing access/tenant behavior.

Local validation commands:

    dotnet restore foundation-backend.slnx
    dotnet build foundation-backend.slnx -c Release --no-restore
    dotnet test tests/Shinera.Identity.Tests/Shinera.Identity.Tests.csproj -c Release --no-build
    dotnet list foundation-backend.slnx package --include-transitive

Verify there is no AutoMapper dependency and that generated files under obj/<configuration>/<framework>/foundation-mapping contain the expected declared pairs. Do not merge on a queued or failed check.
