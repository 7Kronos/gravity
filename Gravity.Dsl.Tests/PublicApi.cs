using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

namespace Gravity.Dsl.Tests;

/// <summary>Public members of an assembly, one signature per line, as a compiled plugin binds to them.</summary>
internal static class PublicApi
{
    private const BindingFlags Declared =
        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;

    public static SortedSet<string> Of(Assembly assembly)
    {
        var lines = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var type in assembly.GetExportedTypes())
        {
            string name = type.FullName!;
            lines.Add(name);
            if (type.IsEnum)
            {
                foreach (var value in Enum.GetValues(type)) lines.Add(name + "." + value + " = " + Convert.ToInt64(value));
                continue;
            }
            foreach (var m in type.GetMembers(Declared))
            {
                if (m is MethodBase { IsPublic: false, IsFamily: false } or FieldInfo { IsPublic: false, IsFamily: false }) continue;
                if (m is not (MethodBase or FieldInfo)) continue;
                lines.Add(name + ": " + m);
            }
        }
        return lines;
    }
}
