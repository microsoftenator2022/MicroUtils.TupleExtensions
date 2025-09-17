using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace TupleExtensions;

static class Extensions
{
    public static IEnumerable<ITypeSymbol> GetAllTypeArguments(this INamedTypeSymbol t, CancellationToken ct)
    {
        if (!t.IsGenericType)
            yield break;

        foreach (var ta in t.TypeArguments)
        {
            if (ct.IsCancellationRequested)
                yield break;

            if (ta is INamedTypeSymbol nt && nt.IsGenericType)
                foreach (var nta in nt.GetAllTypeArguments(ct))
                {
                    if (ct.IsCancellationRequested)
                        yield break;

                    yield return nta;
                }
            else
                yield return ta;
        }
    }
}

[Generator]
public class TupleExtensionGenerator : IIncrementalGenerator
{
    static bool IsValueTuple(INamedTypeSymbol t) => t.Name == "ValueTuple" && t.IsGenericType;

    static ITypeSymbol ConstructUnboundRecursive(ITypeSymbol t, CancellationToken ct)
    {
        if (t is not INamedTypeSymbol nts || !nts.IsGenericType)
            return t;

        var typeArgs = new ITypeSymbol[nts.TypeArguments.Length];

        for (var i = 0; i < nts.TypeArguments.Length; i++)
        {
            if (ct.IsCancellationRequested)
                break;

            if (nts.TypeArguments[i] is INamedTypeSymbol n && n.IsGenericType)
                typeArgs[i] = ConstructUnboundRecursive(nts.TypeArguments[i], ct);
            else
                typeArgs[i] = nts.ConstructedFrom.TypeArguments[i];
        }

        return nts.ConstructedFrom.Construct([.. typeArgs]);
    }

    static (string typeString, ImmutableArray<string> genericParams) GenericTupleTypeString(INamedTypeSymbol t, CancellationToken ct)
    {
        var typeString = ConstructUnboundRecursive(t, ct).ToString();

        var i = 0;
        var results = new List<string>();
        var currentMatch = TypeParamRegex.Match(typeString);
        while (currentMatch.Success)
        {
            if (ct.IsCancellationRequested)
                break;

            var result = currentMatch.Result($"T{++i}");
            results.Add(result);
            typeString = typeString.Remove(currentMatch.Index, currentMatch.Length).Insert(currentMatch.Index, result);
            currentMatch = TypeParamRegex.Match(typeString, currentMatch.Index + result.Length);
        }

        return (typeString, results.ToImmutableArray());
    }

    static readonly Regex TypeParamRegex = new(@"T\d+");

    static string MakeFlattenMethod(INamedTypeSymbol t, CancellationToken ct)
    {
        var (typeString, genericParams) = GenericTupleTypeString(t, ct);

        var genericParametersString = string.Join(", ", genericParams);

        return $@"
        public static ({genericParametersString}) Flatten<{genericParametersString}>(this {typeString} tuple)
        {{
            var {typeString.Replace("T", "item")} = tuple;
            return ({genericParametersString.Replace("T", "item")});
        }}";
    }

    //static string MakeAddMethod(int count)
    //{
    //    var typeParams = string.Join(", ", Enumerable.Range(1, count).Select(i => $"T{i}"));

    //    return $@"
    //    public static ({typeParams}, T) AddValue<{typeParams}, T>(this ({typeParams}) tuple, T item)
    //    {{
    //        var ({typeParams.Replace("T", "item")}) = tuple;
    //        return ({typeParams.Replace("T", "item")}, item);
    //    }}";
    //}

    static string MakeToArrayMethod(int count)
    {
        var items = string.Join(", ", Enumerable.Range(1, count).Select(i => $"item{i}"));
        var tupleType = string.Join(", ", Enumerable.Range(1, count).Select(_ => "T"));
        
        return $@"
        public static T[] ToArray<T>(this ({tupleType}) tuple)
        {{
            var ({items}) = tuple;
            return new T[] {{ {items} }};
        }}";
    }

    const string AggressiveInliningAttribute = "        [MethodImpl(MethodImplOptions.AggressiveInlining)]";

    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        static IEnumerable<INamedTypeSymbol> GetNestedTupleTypesAndSelf(INamedTypeSymbol t)
        {
            yield return t;

            foreach (var nestedTuple in t.TypeArguments.OfType<INamedTypeSymbol>().Where(IsValueTuple).SelectMany(GetNestedTupleTypesAndSelf))
                yield return nestedTuple;
        }

        var types = context.SyntaxProvider.CreateSyntaxProvider(
            static (n, _) => n
                is ParameterSyntax
                or LocalDeclarationStatementSyntax
                or MemberAccessExpressionSyntax
                or IdentifierNameSyntax
                or InvocationExpressionSyntax,
            static (c , ct) => c.SemanticModel.GetTypeInfo(c.Node, ct).Type)
            .SelectMany((t, ct) =>
                t is INamedTypeSymbol n && IsValueTuple(n)
                ? GetNestedTupleTypesAndSelf(n).ToImmutableArray()
                : ImmutableArray<INamedTypeSymbol>.Empty)
            .Collect()
            .SelectMany((ts, _) => ts.Distinct(SymbolEqualityComparer.Default).OfType<INamedTypeSymbol>());

        context.RegisterSourceOutput(types.Collect(), (spc, ts) =>
        {
            var sb = new StringBuilder();
            
            sb = sb.AppendLine($@"
using System.Runtime.CompilerServices;

namespace TupleExtensions
{{
    internal static class TupleExtensions
    {{");

            var arities = ts.Select(t => t.GetAllTypeArguments(spc.CancellationToken).Count()).Distinct();

            foreach (var t in ts.Where(t => t.TypeArguments.OfType<INamedTypeSymbol>().Any(IsValueTuple)))
            {
                if (spc.CancellationToken.IsCancellationRequested)
                    break;

                var unbound = (INamedTypeSymbol)ConstructUnboundRecursive(t, spc.CancellationToken);

                sb = sb.Append(AggressiveInliningAttribute);
                sb = sb.AppendLine(MakeFlattenMethod(unbound, spc.CancellationToken));
            }

            foreach (var count in arities)
            {
                if (spc.CancellationToken.IsCancellationRequested)
                    break;

                //sb = sb.Append(AggressiveInliningAttribute);
                //sb = sb.AppendLine(MakeAddMethod(count));

                sb = sb.AppendLine(MakeToArrayMethod(count));
            }

            sb = sb.AppendLine(@"
    }
}");

            if (!spc.CancellationToken.IsCancellationRequested)
                spc.AddSource("TupleExtensions.generated.cs", sb.ToString());
        });
    }
}
