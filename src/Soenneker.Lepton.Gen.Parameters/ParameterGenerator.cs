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
    private const string Root = "Soenneker.Lepton.Suite.LeptonComponent";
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

    private static bool IsRoot(INamedTypeSymbol type) => type.Name == "LeptonComponent" && type.ToDisplayString() == Root;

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
                if (direct is null && type.Name == "ParameterAttribute" && type.ToDisplayString() == "Microsoft.AspNetCore.Components.ParameterAttribute")
                    direct = attribute;
                if (cascade is null && type.Name == "CascadingParameterAttributeBase" && type.ToDisplayString() == "Microsoft.AspNetCore.Components.CascadingParameterAttributeBase")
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

    private static void Emit(SourceProductionContext context, INamedTypeSymbol type, Compilation compilation, INamedTypeSymbol? dictionary,
        Dictionary<ISymbol, (AttributeData? Direct, AttributeData? Cascade)> bindings)
    {
        var containers = new Stack<INamedTypeSymbol>();
        for (INamedTypeSymbol? current = type; current is not null; current = current.ContainingType)
        {
            if (current.DeclaringSyntaxReferences.Any(r => r.GetSyntax() is ClassDeclarationSyntax c && !c.Modifiers.Any(SyntaxKind.PartialKeyword)))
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
            foreach (IPropertySymbol property in current.GetMembers().OfType<IPropertySymbol>())
            {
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
                bool capture = direct?.NamedArguments.Any(a => a.Key == "CaptureUnmatchedValues" && a.Value.Value is true) == true;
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
                else if (current.DeclaringSyntaxReferences.Length == 0
                    ? !current.GetMembers("FindGeneratedParameter").Any()
                    : current.DeclaringSyntaxReferences.Any(r => r.GetSyntax() is ClassDeclarationSyntax c && !c.Modifiers.Any(SyntaxKind.PartialKeyword)))
                    invalid = "Base component '" + current.Name + "' declares parameters without generated bindings.";
            }
        }

        string qualifiedName = type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        var source = new StringBuilder("// <auto-generated/>\n#nullable enable\n#pragma warning disable BL0005\n");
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
                for (int index = 0; index < properties.Count; index++)
                {
                    IPropertySymbol property = properties[index];
                    var (direct, cascade) = FindBindings(property, bindings);
                    bool acceptsDirect = direct is not null && (cascade is null || cascade.AttributeClass?.ToDisplayString() == "Microsoft.AspNetCore.Components.SupplyParameterFromQueryAttribute");
                    bool capture = direct?.NamedArguments.Any(a => a.Key == "CaptureUnmatchedValues" && a.Value.Value is true) == true;
                    string name = SymbolDisplay.FormatLiteral(property.Name, true);
                    source.Append("private static readonly ").Append(Descriptor).Append(" __leptonParameter").Append(index)
                        .Append(" = new(").Append(name).Append(", static (component, value) => ((")
                        .Append(qualifiedName).Append(")component).@")
                        .Append(property.Name).Append(" = value is null ? default! : (")
                        .Append(property.Type.ToDisplayString(QualifiedType)).Append(")value, ")
                        .Append(cascade is not null ? "true" : "false").Append(", ").Append(acceptsDirect ? "true" : "false").Append(", ")
                        .Append(capture ? "true" : "false").AppendLine(");");
                }
                // Keep bounded lookup cost for large parameter sets; small components avoid hashing entirely.
                if (properties.Count > 8)
                {
                    source.Append("private static readonly global::System.Collections.Generic.Dictionary<string, ").Append(Descriptor)
                        .Append("> __leptonParameters = new(").Append(properties.Count).AppendLine(", global::System.StringComparer.OrdinalIgnoreCase) {");
                    for (int index = 0; index < properties.Count; index++)
                        source.Append('[').Append(SymbolDisplay.FormatLiteral(properties[index].Name, true))
                            .Append("] = __leptonParameter").Append(index).AppendLine(",");
                    source.AppendLine("};");
                    source.Append("protected override ").Append(Descriptor).AppendLine("? FindGeneratedParameter(string name) => __leptonParameters.TryGetValue(name, out var parameter) ? parameter : base.FindGeneratedParameter(name);");
                    source.AppendLine("protected override bool TryApplyGeneratedParameter(in global::Microsoft.AspNetCore.Components.ParameterValue parameter, in global::Microsoft.AspNetCore.Components.ParameterView parameters, out bool capture) => TryApplyGeneratedParameterDescriptor(parameter, parameters, out capture);");
                }
                else
                {
                    source.Append("protected override ").Append(Descriptor).AppendLine("? FindGeneratedParameter(string name) {");
                    source.AppendLine("switch (name.Length) {");
                    foreach (var group in properties.Select((property, index) => (property, index)).GroupBy(item => item.property.Name.Length).OrderBy(group => group.Key))
                    {
                        source.Append("case ").Append(group.Key).AppendLine(":");
                        foreach (var item in group)
                            source.Append("if (global::System.String.Equals(name, ")
                                .Append(SymbolDisplay.FormatLiteral(item.property.Name, true))
                                .Append(", global::System.StringComparison.OrdinalIgnoreCase)) return __leptonParameter").Append(item.index).AppendLine(";");
                        source.AppendLine("break;");
                    }
                    source.AppendLine("} return base.FindGeneratedParameter(name); }");
                }
                if (captureName is not null && properties.Any(p => p.Name == captureName))
                    source.Append("protected override ").Append(Descriptor).Append("? GeneratedCaptureParameter => __leptonParameter")
                        .Append(properties.FindIndex(property => property.Name == captureName)).AppendLine(";");

                if (properties.Count <= 8)
                {
                    source.AppendLine("protected override bool TryApplyGeneratedParameter(in global::Microsoft.AspNetCore.Components.ParameterValue parameter, in global::Microsoft.AspNetCore.Components.ParameterView parameters, out bool capture) {");
                    source.AppendLine("capture = false; switch (parameter.Name.Length) {");
                    foreach (var group in properties.GroupBy(property => property.Name.Length).OrderBy(group => group.Key))
                    {
                        source.Append("case ").Append(group.Key).AppendLine(":");
                        foreach (IPropertySymbol property in group)
                        {
                            var (direct, cascade) = FindBindings(property, bindings);
                            bool acceptsDirect = direct is not null && (cascade is null || cascade.AttributeClass?.ToDisplayString() == "Microsoft.AspNetCore.Components.SupplyParameterFromQueryAttribute");
                            bool capture = direct?.NamedArguments.Any(a => a.Key == "CaptureUnmatchedValues" && a.Value.Value is true) == true;
                            source.Append("if (global::System.String.Equals(parameter.Name, ").Append(SymbolDisplay.FormatLiteral(property.Name, true))
                                .AppendLine(", global::System.StringComparison.OrdinalIgnoreCase)) {");
                            if (cascade is null) source.AppendLine("if (parameter.Cascading) return false;");
                            else
                            {
                                if (!acceptsDirect) source.AppendLine("if (!parameter.Cascading) return false;");
                                if (direct is not null) source.AppendLine("if (parameter.Cascading && HasDirectParameter(parameters, parameter.Name)) return true;");
                            }
                            source.Append("this.@").Append(property.Name).Append(" = parameter.Value is null ? default! : (")
                                .Append(property.Type.ToDisplayString(QualifiedType)).AppendLine(")parameter.Value;");
                            if (capture) source.AppendLine("capture = true;");
                            source.AppendLine("return true; }");
                        }
                        source.AppendLine("break;");
                    }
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
