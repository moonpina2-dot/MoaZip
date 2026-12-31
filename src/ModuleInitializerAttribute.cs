// ModuleInitializer is recognized by Roslyn but not declared in .NET Framework.
namespace System.Runtime.CompilerServices;

[AttributeUsage(AttributeTargets.Method)]
internal sealed class ModuleInitializerAttribute : Attribute { }
