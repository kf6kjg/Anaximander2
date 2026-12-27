using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

namespace Anaximander.Reuse;

/// <summary>
/// What code draws the tiles (ADR 0100): the module version ids of the application's own assemblies that can change one, which the compiler makes from their content, and the
/// versions of the libraries that decode, draw and encode. Nothing here is raised by hand: any rebuilt code draws every region once.
/// </summary>
internal static class CodeIdentity {
    /// <summary>Which processor draws. A renderer that runs elsewhere takes another name, so tiles of one are never kept for the other.</summary>
    internal const string Executor = "cpu";

    private static readonly Lazy<string> Own = new(() => Of(
        [typeof(OBBRenderer).Assembly, typeof(DataReader.Region).Assembly, typeof(Configuration.AppConfiguration).Assembly],
        [typeof(SkiaSharp.SKBitmap).Assembly, typeof(CoreJ2K.J2kImage).Assembly, typeof(LibreMetaverse.UUID).Assembly, typeof(LibreMetaverse.Vector3).Assembly],
        $"skia-native {SkiaSharp.SkiaSharpVersion.Native}"));

    /// <summary>This process's code.</summary>
    internal static string Current => Own.Value;

    internal static string Of(IEnumerable<Assembly> own, IEnumerable<Assembly> libraries, string native) => string.Join("; ",
        own.Select(assembly => $"{assembly.GetName().Name} {assembly.ManifestModule.ModuleVersionId:N}")
            .Concat(libraries.Distinct().Select(assembly => $"{assembly.GetName().Name} {assembly.GetName().Version} {assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion}"))
            .Append(native).Append($"executor {Executor}"));
}
