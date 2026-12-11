using Application.SharedKernel.Abstractions.Mapping;
using Application.SharedKernel.Models;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Modules.System.Identity.Domain.Entities;
using Modules.System.Identity.Application.Features.Permissions.Commands;
using Modules.System.Identity.Application.Features.Permissions.Queries;
using Modules.System.Identity.Application.Features.Roles.Queries;
using Modules.System.Identity.Application.Features.Users.Commands;
using Modules.System.Identity.Application.Features.Tenants.Queries;
using Roles.System.Identity.Application.Features.Roles.Commands;
using Roles.System.Identity.Application.Features.Roles.Queries;
using Xunit;

namespace Shinera.Identity.Tests.Mapping;

// These are new declarations in a different assembly. No explicit mapper or
// per-type DI registration is supplied: the same marker workflow must work.
public sealed class MappingProbeEntity
{
    public Guid Id { get; set; }
    public string Name { get; set; } = "";
    public string NormalizedName { get; set; } = "";
    public string InternalSecret { get; set; } = "";
    public bool IsActive { get; set; }
}

public record MappingProbeDto : MapFrom<MappingProbeEntity>, IQueryFilter<MappingProbeEntity>
{
    public Guid Id { get; set; }
    public string Name { get; set; } = "";
    public bool IsActive { get; set; }

    public static IQueryable<MappingProbeEntity> Apply(IQueryable<MappingProbeEntity> query, string? text)
        => string.IsNullOrEmpty(text) ? query : query.Where(x => x.Name.Contains(text));
}

public record MappingProbeLookup : IMapFrom<MappingProbeEntity>
{
    public Guid Id { get; set; }
    public required string Title { get; set; }

    public void Mapping(Profile profile)
        => profile.CreateMap<MappingProbeEntity, MappingProbeLookup>()
            .ForMember(x => x.Title, opt => opt.MapFrom(x => x.Name));
}

public record MappingProbeUpdate : MapTo<MappingProbeEntity>
{
    public Guid Id { get; set; }
    public string Name { get; set; } = "";
    public bool IsActive { get; set; }

    public override void Mapping(Profile profile)
    {
        profile.CreateMap<MappingProbeUpdate, MappingProbeEntity>()
            .ForMember(x => x.Id, opt => opt.Ignore())
            .ForMember(x => x.NormalizedName, opt => opt.MapFrom(x => x.Name.Trim().ToUpperInvariant()));
    }
}

public sealed class MapperlyCompatibilityTests
{
    private static ServiceProvider Services()
    {
        var services = new ServiceCollection();
        services.AddFoundationMapping(typeof(Role).Assembly);
        services.AddFoundationMapping(typeof(MappingProbeDto).Assembly);
        // Same assembly registration must be idempotent.
        services.AddFoundationMapping(typeof(Role).Assembly);
        return services.BuildServiceProvider();
    }

    [Fact]
    public void Marker_declarations_register_automatically_and_generic_contract_is_shared()
    {
        using var services = Services();
        var mapper = services.GetRequiredService<IMapper>();
        Assert.Same(mapper, services.GetRequiredService<IObjectMapper>());
        Assert.Same(mapper.ConfigurationProvider, services.GetRequiredService<IConfigurationProvider>());
        var entity = new MappingProbeEntity { Id = Guid.NewGuid(), Name = "Customer", IsActive = true };
        Assert.Equal(entity.Id, mapper.Map<MappingProbeDto>(entity).Id);
        Assert.Equal(entity.Name, mapper.Map<MappingProbeEntity, MappingProbeDto>(entity).Name);
        Assert.Equal("Customer", mapper.Map<MappingProbeLookup>(entity).Title);
        Assert.Single(mapper.MapList<MappingProbeDto>(new[] { entity }));
        var query = new[] { entity }.AsQueryable();
        Assert.Equal("Customer", query.ProjectTo<MappingProbeLookup>(mapper.ConfigurationProvider).Single().Title);
        Assert.Equal(entity.Id, mapper.ProjectTo<MappingProbeEntity, MappingProbeDto>(query).Single().Id);
        Assert.Throws<InvalidOperationException>(() => mapper.Map<MappingProbeDto>(new object()));
        Assert.Throws<InvalidOperationException>(() => new[] { new object() }.AsQueryable()
            .ProjectTo<MappingProbeDto>(mapper.ConfigurationProvider));
        Assert.Throws<InvalidOperationException>(() => services.GetRequiredService<MappingRegistry>()
            .Register<object, string>(_ => "not allowed after publication"));
    }

    [Fact]
    public void Update_preserves_the_existing_instance_identity_and_unmapped_fields()
    {
        using var services = Services();
        var mapper = services.GetRequiredService<IMapper>();
        var id = Guid.NewGuid();
        var entity = new MappingProbeEntity { Id = id, InternalSecret = "preserved", IsActive = true };
        var command = new MappingProbeUpdate { Id = Guid.NewGuid(), Name = " new ", IsActive = false };

        var mapped = mapper.Map(command, entity);

        Assert.Same(entity, mapped);
        Assert.Equal(id, entity.Id);
        Assert.Equal(" new ", entity.Name);
        Assert.Equal("NEW", entity.NormalizedName);
        Assert.Equal("preserved", entity.InternalSecret);
        Assert.False(entity.IsActive);
    }

    [Fact]
    public void Identity_custom_mapping_preserves_normalization_and_role_tenant_scope()
    {
        using var services = Services();
        var mapper = services.GetRequiredService<IMapper>();
        var tenantId = Guid.NewGuid();
        var create = new RoleCreateCommand { Name = " example ", StorageTenantId = tenantId, IsActive = true };
        var role = mapper.Map<Role>(create);
        Assert.Equal("EXAMPLE", role.NormalizedName);
        Assert.Null(role.TenantId); // Only the authorized handler assigns the storage tenant.
        role.TenantId = tenantId;
        role.Scope = RoleScope.System;
        var id = role.Id;
        var command = new RoleUpdateCommand { Id = id, Name = " updated ", Description = "description", IsActive = false };
        Assert.Same(role, mapper.Map(command, role));
        Assert.Equal(id, role.Id);
        Assert.Equal(tenantId, role.TenantId);
        Assert.Equal(RoleScope.System, role.Scope);
        Assert.Equal("UPDATED", role.NormalizedName);
        Assert.False(role.IsActive);
        Assert.Equal(" updated ", mapper.Map<RoleLookupDto>(role).Title);

        var avatar = Guid.NewGuid();
        var user = mapper.Map<User>(new UserCreateCommand
        {
            Username = "ExampleUser", Password = "not-a-hash", Email = "person@example.test",
            Firstname = "First", Lastname = "Last", Avatar = avatar
        });
        Assert.Equal("ExampleUser", user.UserName);
        Assert.Equal("exampleuser", user.NormalizedUserName);
        Assert.Equal("PERSON@EXAMPLE.TEST", user.NormalizedEmail);
        Assert.Equal("First", user.FirstName);
        Assert.Equal("Last", user.LastName);
        Assert.Equal(avatar, user.ImageId);
        Assert.NotEqual("not-a-hash", user.PasswordHash);

        var tenant = new Tenant { Slug = "example", Domain = "example.test", Name = "Example" };
        Assert.Equal("example-example.test", mapper.Map<TenantResloveBySlugDto>(tenant).Code);
        tenant.Domain = null;
        Assert.Equal("example", mapper.Map<TenantResloveBySlugDto>(tenant).Code);
    }

    [Fact]
    public void Permission_custom_collections_and_ignored_update_members_are_preserved()
    {
        using var services = Services();
        var mapper = services.GetRequiredService<IMapper>();
        var api = Guid.NewGuid();
        var ui = Guid.NewGuid();
        var entity = mapper.Map<Permission>(new PermissionCreateCommand
        {
            Code = "TEST", Name = "Test", ResourceId = Guid.NewGuid(), IsActive = true,
            PermissionResources =
            [
                new PermissionResource { Id = api, Type = "API" },
                new PermissionResource { Id = ui, Type = "UI" }
            ]
        });
        Assert.Equal(api, Assert.Single(entity.ApiResources).ApiResourceId);
        Assert.Equal(ui, Assert.Single(entity.UiResources!).UiResourceId);
        var id = entity.Id;
        var apis = entity.ApiResources;
        var uis = entity.UiResources;

        mapper.Map(new PermissionUpdateCommand
        {
            Id = Guid.NewGuid(), Code = "UPDATED", Name = "Updated",
            ResourceId = Guid.NewGuid(), IsActive = false, PermissionResources = []
        }, entity);
        Assert.Equal(id, entity.Id);
        Assert.Same(apis, entity.ApiResources);
        Assert.Same(uis, entity.UiResources);
        Assert.Equal("UPDATED", entity.Code);

        var dto = new[] { entity }.AsQueryable()
            .ProjectTo<PermissionGetByIdDto>(mapper.ConfigurationProvider).Single();
        Assert.Contains(dto.PermissionResources!, x => x.Id == api && x.Type == "API");
        Assert.Contains(dto.PermissionResources!, x => x.Id == ui && x.Type == "UI");
    }

    [Fact]
    public async Task ProjectTo_and_paged_list_keep_the_relational_query_and_existing_contract()
    {
        using var services = Services();
        var mapper = services.GetRequiredService<IMapper>();
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<ProbeDb>().UseSqlite(connection).Options;
        await using var db = new ProbeDb(options);
        await db.Database.EnsureCreatedAsync();
        db.Probes.AddRange(
            new MappingProbeEntity { Id = Guid.NewGuid(), Name = "Beta", InternalSecret = "secret", IsActive = true },
            new MappingProbeEntity { Id = Guid.NewGuid(), Name = "Alpha", InternalSecret = "secret", IsActive = true },
            new MappingProbeEntity { Id = Guid.NewGuid(), Name = "Hidden", InternalSecret = "secret", IsActive = false });
        await db.SaveChangesAsync();

        var query = db.Probes.AsNoTracking().Where(x => x.IsActive)
            .ProjectTo<MappingProbeLookup>(mapper.ConfigurationProvider);
        var sql = query.ToQueryString();
        Assert.Contains("SELECT", sql);
        Assert.Contains("Name", sql);
        Assert.DoesNotContain("InternalSecret", sql);
        Assert.DoesNotContain("NormalizedName", sql);
        Assert.Equal(2, (await query.ToListAsync()).Count);
        Assert.Equal(2, (await db.Probes.AsNoTracking().Where(x => x.IsActive)
            .ProjectToListAsync<MappingProbeLookup>(mapper.ConfigurationProvider)).Count);

        var request = new PageFilter<MappingProbeEntity, MappingProbeDto>
        {
            PageNumber = 1, PageSize = 10, SortBy = nameof(MappingProbeEntity.Name),
            IsDescending = false,
            Filters = [new Filter { FilterBy = "__global", OperatorType = "contains", Value = "a" }]
        };
        var page = await request.ToPaging(db.Probes.Where(x => x.IsActive), mapper);
        Assert.Equal(2, page.TotalCount);
        Assert.Equal(1, page.TotalPages);
        Assert.Equal(1, page.PageNumber);
        Assert.Equal(new[] { "Alpha", "Beta" }, page.Data.Select(x => x.Name).ToArray());
        Assert.False(page.HasNextPage);
        Assert.False(page.HasPreviousPage);
    }

    private sealed class ProbeDb(DbContextOptions<ProbeDb> options) : DbContext(options)
    {
        public DbSet<MappingProbeEntity> Probes => Set<MappingProbeEntity>();
    }
}
