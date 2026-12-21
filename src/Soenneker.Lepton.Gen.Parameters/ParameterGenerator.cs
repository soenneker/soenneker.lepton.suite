using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Soenneker.Lepton.Gen.Parameters;

[Generator]
public sealed class ParameterGenerator : IIncrementalGenerator
{
    private const string Descriptor = "global::Soenneker.Lepton.Suite.SharedParameterProperty";
    private static readonly SymbolDisplayFormat QualifiedType = SymbolDisplayFormat.FullyQualifiedFormat.WithMiscellaneousOptions(
        SymbolDisplayFormat.FullyQualifiedFormat.MiscellaneousOptions | SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier);
    private static readonly DiagnosticDescriptor PartialRequired = new("LPT001", "Partial component required",
        "Component '{0}' must be partial to generate AOT-safe parameter bindings", "Lepton", DiagnosticSeverity.Error, true);

    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var candidates = context.SyntaxProvider.CreateSyntaxProvider(
            // Every derived type has at least one declaration with a base list.
            static (node, _) => node is ClassDeclarationSyntax { BaseList: not null },
            static (ctx, _) => ctx.SemanticModel.GetDeclaredSymbol((ClassDeclarationSyntax)ctx.Node) as INamedTypeSymbol);
        context.RegisterSourceOutput(candidates.Collect().Combine(context.CompilationProvider), static (ctx, input) =>
        {
            var seen = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
            var bindings = new Dictionary<ISymbol, (AttributeData? Direct, AttributeData? Cascade)>(SymbolEqualityComparer.Default);
            INamedTypeSymbol? dictionary = input.Right.GetTypeByMetadataName("System.Collections.Generic.Dictionary`2")?.Construct(
                input.Right.GetSpecialType(SpecialType.System_String), input.Right.GetSpecialType(SpecialType.System_Object));
            foreach (INamedTypeSymbol? type in input.Left)
            {
                ctx.CancellationToken.ThrowIfCancellationRequested();
                if (type is null || !seen.Add(type) || !IsComponent(type)) continue;
                Emit(ctx, type, input.Right, dictionary, bindings);
            }
        });
    }

    private static bool IsComponent(INamedTypeSymbol type)
    {
        for (INamedTypeSymbol? current = type.BaseType; current is not null; current = current.BaseType)
            if (IsRoot(current)) return true;
        return false;
    }

    private static bool IsRoot(INamedTypeSymbol type) =>
        type is { Name: "LeptonComponent", Arity: 0, ContainingType: null } &&
        type.ContainingNamespace is { Name: "Suite", ContainingNamespace: { Name: "Lepton",
            ContainingNamespace: { Name: "Soenneker", ContainingNamespace.IsGlobalNamespace: true } } };

    private static bool IsComponentAttribute(INamedTypeSymbol? type, string name) =>
        type is { Arity: 0, ContainingType: null } && type.Name == name &&
        type.ContainingNamespace is { Name: "Components", ContainingNamespace: { Name: "AspNetCore",
            ContainingNamespace: { Name: "Microsoft", ContainingNamespace.IsGlobalNamespace: true } } };

    private static (AttributeData? Direct, AttributeData? Cascade) FindBindings(IPropertySymbol property,
        Dictionary<ISymbol, (AttributeData? Direct, AttributeData? Cascade)> bindings)
    {
        if (bindings.TryGetValue(property, out var cached)) return cached;

        AttributeData? direct = null;
        AttributeData? cascade = null;
        foreach (var attribute in property.GetAttributes())
        {
            for (var type = attribute.AttributeClass; type is not null; type = type.BaseType)
            {
                if (direct is null && IsComponentAttribute(type, "ParameterAttribute"))
                    direct = attribute;
                if (cascade is null && IsComponentAttribute(type, "CascadingParameterAttributeBase"))
                    cascade = attribute;
            }
        }
        if ((direct is null || cascade is null) && property.OverriddenProperty is { } parent)
        {
            var inherited = FindBindings(parent, bindings);
            direct ??= inherited.Direct;
            cascade ??= inherited.Cascade;
        }
        return bindings[property] = (direct, cascade);
    }

    private static string TypeName(INamedTypeSymbol type) => "@" + type.Name +
        (type.TypeParameters.Length == 0 ? "" : "<" + string.Join(", ", type.TypeParameters.Select(p => "@" + p.Name)) + ">");

    private static bool IsPartial(INamedTypeSymbol type)
    {
        foreach (SyntaxReference reference in type.DeclaringSyntaxReferences)
            if (reference.GetSyntax() is ClassDeclarationSyntax declaration && !declaration.Modifiers.Any(SyntaxKind.PartialKeyword))
                return false;
        return true;
    }

    private static bool CapturesUnmatched(AttributeData? attribute)
    {
        if (attribute is null) return false;
        foreach (var argument in attribute.NamedArguments)
            if (argument.Key == "CaptureUnmatchedValues" && argument.Value.Value is true)
                return true;
        return false;
    }

    private static void Emit(SourceProductionContext context, INamedTypeSymbol type, Compilation compilation, INamedTypeSymbol? dictionary,
        Dictionary<ISymbol, (AttributeData? Direct, AttributeData? Cascade)> bindings)
    {
        var containers = new Stack<INamedTypeSymbol>();
        for (INamedTypeSymbol? current = type; current is not null; current = current.ContainingType)
        {
            if (!IsPartial(current))
            {
                if (RequiresBindings(type))
                    context.ReportDiagnostic(Diagnostic.Create(PartialRequired, current.Locations.FirstOrDefault(), current.Name));
                return;
            }
            containers.Push(current);
        }

        var properties = new List<IPropertySymbol>();
        var names = new Dictionary<string, IPropertySymbol>(StringComparer.OrdinalIgnoreCase);
        string? invalid = null;
        string? captureName = null;
        for (INamedTypeSymbol? current = type; current is not null && !IsRoot(current); current = current.BaseType)
        {
            bool? hasBindings = null;
            foreach (ISymbol member in current.GetMembers())
            {
                if (member is not IPropertySymbol property) continue;
                var (direct, cascade) = FindBindings(property, bindings);
                if (direct is null && cascade is null) continue;
                if (names.TryGetValue(property.Name, out IPropertySymbol? derived))
                {
                    IPropertySymbol? overridden = derived.OverriddenProperty;
                    while (overridden is not null && !SymbolEqualityComparer.Default.Equals(overridden, property)) overridden = overridden.OverriddenProperty;
                    if (overridden is null) invalid = "Duplicate parameter '" + property.Name + "'. Parameter names are case-insensitive.";
                    continue;
                }
                names.Add(property.Name, property);
                if (property.IsStatic || property.IsIndexer || property.SetMethod is null || property.SetMethod.IsInitOnly ||
                    (direct is not null && property.SetMethod.DeclaredAccessibility != Accessibility.Public))
                    invalid = "Parameter '" + property.Name + "' requires an accessible setter.";
                bool capture = CapturesUnmatched(direct);
                if (capture)
                {
                    if (captureName is not null) invalid = "Multiple capture-unmatched parameters.";
                    captureName = property.Name;
                    if (dictionary is not null)
                    {
                        Conversion conversion = ((CSharpCompilation)compilation).ClassifyConversion(dictionary, property.Type);
                        if (!conversion.IsIdentity && !(conversion.IsImplicit && conversion.IsReference))
                            invalid = "Invalid capture-unmatched parameter type for '" + property.Name + "'.";
                    }
                }
                if (SymbolEqualityComparer.Default.Equals(current, type)) properties.Add(property);
                else if (!(hasBindings ??= current.DeclaringSyntaxReferences.Length == 0
                    ? current.GetMembers("FindGeneratedParameter").Length != 0
                    : IsPartial(current)))
                    invalid = "Base component '" + current.Name + "' declares parameters without generated bindings.";
            }
        }

        string qualifiedName = type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        var source = new StringBuilder("// <auto-generated/>\n#nullable enable\n#pragma warning disable BL0005\n", 512 + Math.Min(properties.Count, 16) * 640);
        if (!type.ContainingNamespace.IsGlobalNamespace) source.Append("namespace ").Append(type.ContainingNamespace.ToDisplayString()).AppendLine(" {");
        foreach (INamedTypeSymbol container in containers) source.Append("partial class ").Append(TypeName(container)).AppendLine(" {");
        source.Append("protected override global::System.Type GeneratedParameterType => ");
        if (invalid is not null)
        {
            source.Append("throw new global::System.InvalidOperationException(").Append(SymbolDisplay.FormatLiteral(invalid, true)).AppendLine(");");
        }
        else
        {
            source.Append("typeof(").Append(qualifiedName).AppendLine(");");
            if (properties.Count != 0)
            {
                var literals = new string[properties.Count];
                var small = properties.Count <= 8
                    ? new (int Index, string Type, bool Direct, bool Cascade, bool AcceptsDirect, bool Capture)[properties.Count]
                    : null;
                int captureIndex = -1;
                for (int index = 0; index < properties.Count; index++)
                {
                    IPropertySymbol property = properties[index];
                    var (direct, cascade) = FindBindings(property, bindings);
                    bool acceptsDirect = direct is not null && (cascade is null || IsComponentAttribute(cascade.AttributeClass, "SupplyParameterFromQueryAttribute"));
                    bool capture = property.Name == captureName;
                    string name = literals[index] = SymbolDisplay.FormatLiteral(property.Name, true);
                    string typeName = property.Type.ToDisplayString(QualifiedType);
                    if (capture) captureIndex = index;
                    if (small is not null)
                        small[index] = (index, typeName, direct is not null, cascade is not null, acceptsDirect, capture);
                    source.Append("private static readonly ").Append(Descriptor).Append(" __leptonParameter").Append(index)
                        .Append(" = new(").Append(name).Append(", static (component, value) => ((")
                        .Append(qualifiedName).Append(")component).@")
                        .Append(property.Name).Append(" = value is null ? default! : (")
                        .Append(typeName).Append(")value, ")
                        .Append(cascade is not null ? "true" : "false").Append(", ").Append(acceptsDirect ? "true" : "false").Append(", ")
                        .Append(capture ? "true" : "false").AppendLine(");");
                }
                // Keep bounded lookup cost for large parameter sets; small components avoid hashing entirely.
                if (small is null)
                {
                    source.Append("private static readonly global::System.Collections.Generic.Dictionary<string, ").Append(Descriptor)
                        .Append("> __leptonParameters = new(").Append(properties.Count).AppendLine(", global::System.StringComparer.OrdinalIgnoreCase) {");
                    for (int index = 0; index < properties.Count; index++)
                        source.Append('[').Append(literals[index])
                            .Append("] = __leptonParameter").Append(index).AppendLine(",");
                    source.AppendLine("};");
                    source.Append("protected override ").Append(Descriptor).AppendLine("? FindGeneratedParameter(string name) => __leptonParameters.TryGetValue(name, out var parameter) ? parameter : base.FindGeneratedParameter(name);");
                    source.AppendLine("protected override bool TryApplyGeneratedParameter(in global::Microsoft.AspNetCore.Components.ParameterValue parameter, in global::Microsoft.AspNetCore.Components.ParameterView parameters, out bool capture) => TryApplyGeneratedParameterDescriptor(parameter, parameters, out capture);");
                }
                else
                {
                    source.Append("protected override ").Append(Descriptor).AppendLine("? FindGeneratedParameter(string name) {");
                    source.AppendLine("switch (name.Length) {");
                    // Sort once for both switches. Preserve declaration order within a length.
                    for (int i = 1; i < small.Length; i++)
                    {
                        var item = small[i];
                        int j = i;
                        while (j > 0 && properties[small[j - 1].Index].Name.Length > properties[item.Index].Name.Length)
                        {
                            small[j] = small[j - 1];
                            j--;
                        }
                        small[j] = item;
                    }

                    int length = -1;
                    foreach (var item in small)
                    {
                        int next = properties[item.Index].Name.Length;
                        if (length != next)
                        {
                            if (length >= 0) source.AppendLine("break;");
                            source.Append("case ").Append(next).AppendLine(":");
                            length = next;
                        }
                        source.Append("if (global::System.String.Equals(name, ").Append(literals[item.Index])
                            .Append(", global::System.StringComparison.OrdinalIgnoreCase)) return __leptonParameter").Append(item.Index).AppendLine(";");
                    }
                    source.AppendLine("break;");
                    source.AppendLine("} return base.FindGeneratedParameter(name); }");
                }
                if (captureIndex >= 0)
                    source.Append("protected override ").Append(Descriptor).Append("? GeneratedCaptureParameter => __leptonParameter")
                        .Append(captureIndex).AppendLine(";");

                if (small is not null)
                {
                    source.AppendLine("protected override bool TryApplyGeneratedParameter(in global::Microsoft.AspNetCore.Components.ParameterValue parameter, in global::Microsoft.AspNetCore.Components.ParameterView parameters, out bool capture) {");
                    source.AppendLine("capture = false; switch (parameter.Name.Length) {");
                    int length = -1;
                    foreach (var item in small)
                    {
                        IPropertySymbol property = properties[item.Index];
                        if (length != property.Name.Length)
                        {
                            if (length >= 0) source.AppendLine("break;");
                            length = property.Name.Length;
                            source.Append("case ").Append(length).AppendLine(":");
                        }
                        source.Append("if (global::System.String.Equals(parameter.Name, ").Append(literals[item.Index])
                            .AppendLine(", global::System.StringComparison.OrdinalIgnoreCase)) {");
                        if (!item.Cascade) source.AppendLine("if (parameter.Cascading) return false;");
                        else
                        {
                            if (!item.AcceptsDirect) source.AppendLine("if (!parameter.Cascading) return false;");
                            if (item.Direct) source.AppendLine("if (parameter.Cascading && HasDirectParameter(parameters, parameter.Name)) return true;");
                        }
                        source.Append("this.@").Append(property.Name).Append(" = parameter.Value is null ? default! : (")
                            .Append(item.Type).AppendLine(")parameter.Value;");
                        if (item.Capture) source.AppendLine("capture = true;");
                        source.AppendLine("return true; }");
                    }
                    source.AppendLine("break;");
                    source.AppendLine("} return base.TryApplyGeneratedParameter(parameter, parameters, out capture); }");
                }
            }
        }
        foreach (INamedTypeSymbol _ in containers) source.AppendLine("}");
        if (!type.ContainingNamespace.IsGlobalNamespace) source.AppendLine("}");
        ulong hash = 14695981039346656037UL;
        foreach (char c in qualifiedName) hash = unchecked((hash ^ c) * 1099511628211UL);
        context.AddSource(type.Name + "_" + hash.ToString("x16") + ".Parameters.g.cs", source.ToString());
    }

    private static bool RequiresBindings(INamedTypeSymbol type)
    {
        for (INamedTypeSymbol? current = type; current is not null && !IsRoot(current); current = current.BaseType)
        {
            var optIn = current.GetMembers("UseSharedParameterMetadata").OfType<IPropertySymbol>().FirstOrDefault();
            if (optIn is null) continue;
            return !optIn.DeclaringSyntaxReferences.Any(r => r.GetSyntax() is PropertyDeclarationSyntax p &&
                p.ExpressionBody?.Expression.IsKind(SyntaxKind.FalseLiteralExpression) == true);
        }
        return false;
    }
}
