using Microsoft.Extensions.DependencyInjection;
using Spectre.Console.Cli;

namespace EmberOps.Cli.Infrastructure;

/// <summary>
/// Lets Spectre.Console.Cli create commands through Microsoft.Extensions.DependencyInjection,
/// so a command can take <c>IModelClient</c> (and later the index, the case store...) in its constructor.
/// </summary>
/// <remarks>
/// Spectre has its own small DI abstraction. This adapter is the standard bridge: Spectre registers
/// its commands here, then <see cref="Build"/> turns the collection into a real service provider.
/// </remarks>
internal sealed class TypeRegistrar(IServiceCollection services) : ITypeRegistrar
{
    public ITypeResolver Build() => new TypeResolver(services.BuildServiceProvider());

    public void Register(Type service, Type implementation) =>
        services.AddSingleton(service, implementation);

    public void RegisterInstance(Type service, object implementation) =>
        services.AddSingleton(service, implementation);

    public void RegisterLazy(Type service, Func<object> factory) =>
        services.AddSingleton(service, _ => factory());
}

internal sealed class TypeResolver(ServiceProvider provider) : ITypeResolver, IDisposable
{
    public object? Resolve(Type? type) => type is null ? null : provider.GetService(type);

    public void Dispose() => provider.Dispose();
}
