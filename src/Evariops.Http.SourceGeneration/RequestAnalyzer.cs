using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Evariops.Http.SourceGeneration;

/// <summary>
/// Holds an application to it that what is of a request stays with its handler: the server uses that memory again for the next request, which may be somebody else's. An exchange may be in a variable and be given to other
/// methods, that are waited for; it may not be where it would outlast the handler, nor be had by a thread that nobody waits for. That is what C# has a <c>ref struct</c> do, but for a handler may await, and that one cannot.
/// </summary>
/// <remarks>
/// Each method is looked at by itself: one that is given an exchange is held to the same, so that what it does with it need not be known where it is called. The exchange knows its request as the application runs too, and
/// refuses to be of another (<c>ObjectDisposedException</c>): that is for code that this has not seen.
/// </remarks>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class RequestAnalyzer : DiagnosticAnalyzer
{
    private const string Category = "Evariops.Http", Help = "https://github.com/Evariops/Evariops.Http/blob/main/src/Evariops.Http/README.md#an-exchange-is-of-one-request";

    internal static readonly DiagnosticDescriptor
        Kept = new("EVHTTP007", "What is of a request is kept beyond its handler", "'{0}' is of one request, and ends with its handler: {1}", Category, DiagnosticSeverity.Error, isEnabledByDefault: true, helpLinkUri: Help),
        Alone = new("EVHTTP008", "Nobody waits for a call that has a request", "This call has '{0}', and may go on when the request is over: {1}", Category, DiagnosticSeverity.Error, isEnabledByDefault: true, helpLinkUri: Help);

    /// <inheritdoc/>
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } = [Kept, Alone];

    /// <inheritdoc/>
    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterCompilationStartAction(static start =>
        {
            if (start.Compilation.GetTypeByMetadataName("Evariops.Http.Exchange") is not { } exchange || SymbolEqualityComparer.Default.Equals(exchange.ContainingAssembly, start.Compilation.Assembly))
                return;
            var looks = new Looks([exchange, .. new[] { "Evariops.Http.HttpRequest", "Evariops.Http.HttpResponse", "Evariops.Http.WebSockets.WebSocketLink" }.Select(start.Compilation.GetTypeByMetadataName).OfType<INamedTypeSymbol>()]);
            start.RegisterSymbolAction(looks.AtField, SymbolKind.Field);
            start.RegisterSymbolAction(looks.AtType, SymbolKind.NamedType);
            start.RegisterSymbolAction(looks.AtMethod, SymbolKind.Method);
            start.RegisterOperationAction(looks.AtVariable, OperationKind.ParameterReference, OperationKind.LocalReference);
            start.RegisterOperationAction(looks.AtLambda, OperationKind.AnonymousFunction);
            start.RegisterOperationAction(looks.AtDelegate, OperationKind.MethodReference);
            start.RegisterOperationAction(looks.AtConversion, OperationKind.Conversion);
            start.RegisterOperationAction(looks.AtCreation, OperationKind.ObjectCreation, OperationKind.ArrayCreation, OperationKind.CollectionExpression, OperationKind.AnonymousObjectCreation);
            start.RegisterOperationAction(looks.AtCall, OperationKind.Invocation);
        });
    }

    /// <summary>What it looks for in one compilation.</summary>
    private sealed class Looks(ImmutableArray<INamedTypeSymbol> types)
    {
        private const string Take = "take what you need out of it first, a text or a value";

        private bool Is(ITypeSymbol? type) => type is INamedTypeSymbol named && types.Contains(named.OriginalDefinition is { SpecialType: SpecialType.System_Nullable_T } ? named.TypeArguments[0] : named, SymbolEqualityComparer.Default);

        /// <summary>Whether a value of this type has one of these within. A delegate that takes one has none.</summary>
        private bool Has(ITypeSymbol? type) => Is(type) || type switch
        {
            IArrayTypeSymbol array => Has(array.ElementType),
            INamedTypeSymbol { TypeKind: TypeKind.Delegate } => false,
            INamedTypeSymbol { IsAnonymousType: true } anonymous => anonymous.GetMembers().OfType<IPropertySymbol>().Any(p => Has(p.Type)),
            INamedTypeSymbol named => named.TypeArguments.Any(Has),
            _ => false,
        };

        private static string NameOf(ISymbol symbol) => symbol.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat);

        // ---- Where it is declared -----------------------------------------------------------------------------

        /// <summary>A field outlasts a handler, unless it is of what cannot itself.</summary>
        public void AtField(SymbolAnalysisContext context) => Look((IFieldSymbol)context.Symbol, "field", context);

        private void Look(IFieldSymbol field, string what, SymbolAnalysisContext context)
        {
            if (Has(field.Type) && !field.ContainingType.IsRefLikeType)
                context.ReportDiagnostic(Diagnostic.Create(Kept, (field.AssociatedSymbol ?? field).Locations[0], NameOf(field.Type), $"a {what} has it for longer. Give it to the methods that need it, or {Take}"));
        }

        /// <summary>A property that has a field, which nobody else tells of; and what a type takes between its name and its braces, which is a field of it once a member uses it.</summary>
        public void AtType(SymbolAnalysisContext context)
        {
            var type = (INamedTypeSymbol)context.Symbol;
            foreach (IFieldSymbol field in type.GetMembers().OfType<IFieldSymbol>().Where(static f => f is { IsImplicitlyDeclared: true, AssociatedSymbol: IPropertySymbol }))
                Look(field, "property", context);
            if (type.IsRecord || type.IsRefLikeType)
                return;
            foreach (IParameterSymbol parameter in type.InstanceConstructors.Where(c => c.DeclaringSyntaxReferences.Any(r => r.GetSyntax(context.CancellationToken) is TypeDeclarationSyntax)).SelectMany(static c => c.Parameters).Where(p => Has(p.Type)))
                context.ReportDiagnostic(Diagnostic.Create(Kept, parameter.Locations[0], NameOf(parameter.Type), $"what a type takes here is a field of it. Give it to the methods that need it, or {Take}"));
        }

        /// <summary>One that nobody can wait for, or that goes on each time it is asked for more.</summary>
        public void AtMethod(SymbolAnalysisContext context)
        {
            var method = (IMethodSymbol)context.Symbol;
            if (method.Parameters.FirstOrDefault(p => Has(p.Type)) is not { } parameter)
                return;
            if (method is { IsAsync: true, ReturnsVoid: true })
                context.ReportDiagnostic(Diagnostic.Create(Alone, method.Locations[0], NameOf(parameter.Type), "nobody can wait for an 'async void'. Have it return a ValueTask"));
            else if (method.DeclaringSyntaxReferences.Any(r => IsIterator(r.GetSyntax(context.CancellationToken))))
                context.ReportDiagnostic(Diagnostic.Create(Kept, parameter.Locations[0], NameOf(parameter.Type), $"what this gives may be gone over later. Have it return a list, or {Take}"));
        }

        private static bool IsIterator(SyntaxNode method) =>
            method.DescendantNodes(static n => n is not (AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax) || n.Parent is null).Any(static n => n is YieldStatementSyntax);

        // ---- Where it is used ---------------------------------------------------------------------------------

        /// <summary>A lambda that has one may be called by anybody at any time. A function within a method may not, as long as it is called and not handed on.</summary>
        public void AtVariable(OperationAnalysisContext context)
        {
            (ISymbol variable, ITypeSymbol type) = context.Operation is IParameterReferenceOperation parameter ? ((ISymbol)parameter.Parameter, parameter.Parameter.Type) : (((ILocalReferenceOperation)context.Operation).Local, ((ILocalReferenceOperation)context.Operation).Local.Type);
            if (!Has(type))
                return;
            for (IOperation? at = context.Operation.Parent; at is not null; at = at.Parent)
            {
                if (at is IAnonymousFunctionOperation lambda && !IsWithin(variable, lambda.Symbol))
                {
                    context.ReportDiagnostic(Diagnostic.Create(Kept, context.Operation.Syntax.GetLocation(), variable.Name, $"a lambda that has it may be called later. Write a loop, or {Take}"));
                    return;
                }
            }
        }

        private static bool IsWithin(ISymbol variable, IMethodSymbol function)
        {
            for (ISymbol? at = variable.ContainingSymbol; at is not null; at = at.ContainingSymbol)
            {
                if (SymbolEqualityComparer.Default.Equals(at, function))
                    return true;
            }

            return false;
        }

        /// <summary>A lambda that takes one is held to what a method is.</summary>
        public void AtLambda(OperationAnalysisContext context)
        {
            IMethodSymbol lambda = ((IAnonymousFunctionOperation)context.Operation).Symbol;
            if (lambda is { IsAsync: true, ReturnsVoid: true } && lambda.Parameters.FirstOrDefault(p => Has(p.Type)) is { } parameter)
                context.ReportDiagnostic(Diagnostic.Create(Alone, context.Operation.Syntax.GetLocation(), parameter.Name, "nobody can wait for an 'async void'. Give it where a ValueTask is wanted, as a Handler"));
        }

        /// <summary>A delegate that is made of one of its methods, or of a function that has one.</summary>
        public void AtDelegate(OperationAnalysisContext context)
        {
            var reference = (IMethodReferenceOperation)context.Operation;
            if (reference.Instance is { } instance && Is(instance.Type))
                context.ReportDiagnostic(Diagnostic.Create(Kept, reference.Syntax.GetLocation(), instance.Syntax.ToString(), $"a delegate that has it may be called later. Call the method itself, or {Take}"));
            else if (reference.Method.MethodKind == MethodKind.LocalFunction && WhatHas(reference.Method, reference.SemanticModel, context.CancellationToken) is { } name)
                context.ReportDiagnostic(Diagnostic.Create(Kept, reference.Syntax.GetLocation(), name, $"'{reference.Method.Name}' has it, and a delegate may be called later. Call the function itself, or {Take}"));
        }

        /// <summary>What a function within a method has of it, that is of a request.</summary>
        private string? WhatHas(IMethodSymbol function, SemanticModel? model, CancellationToken cancel)
        {
            if (model is null || function.IsStatic || function.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax(cancel) is not { } syntax || syntax.SyntaxTree != model.SyntaxTree)
                return null;
            return syntax.DescendantNodes().OfType<IdentifierNameSyntax>().Select(i => model.GetSymbolInfo(i, cancel).Symbol)
                .FirstOrDefault(s => s is IParameterSymbol or ILocalSymbol && Has((s as IParameterSymbol)?.Type ?? ((ILocalSymbol)s).Type) && !IsWithin(s, function))?.Name;
        }

        /// <summary>In a box, it goes wherever that does.</summary>
        public void AtConversion(OperationAnalysisContext context)
        {
            var conversion = (IConversionOperation)context.Operation;
            if (!conversion.IsImplicit && conversion.Operand is ILiteralOperation or IDefaultValueOperation)
                return;
            if (Has(conversion.Operand.Type) && conversion.Type is { } to && !Has(to) && (to.SpecialType == SpecialType.System_Object || to.SpecialType == SpecialType.System_ValueType || to.TypeKind is TypeKind.Dynamic) && conversion.OperatorMethod is null)
                context.ReportDiagnostic(Diagnostic.Create(Kept, conversion.Operand.Syntax.GetLocation(), conversion.Operand.Syntax.ToString(), $"as '{NameOf(to)}' it may go anywhere. Give it to what takes an Exchange, or {Take}"));
        }

        /// <summary>A list of them, an array, or an object without a name.</summary>
        public void AtCreation(OperationAnalysisContext context)
        {
            if (!Is(context.Operation.Type) && Has(context.Operation.Type))
                context.ReportDiagnostic(Diagnostic.Create(Kept, context.Operation.Syntax.GetLocation(), NameOf(context.Operation.Type!), $"what has several of them may keep them. Use each as it comes, or {Take}"));
        }

        // ---- Where it goes ------------------------------------------------------------------------------------

        public void AtCall(OperationAnalysisContext context)
        {
            var call = (IInvocationOperation)context.Operation;
            if (call.TargetMethod.TypeArguments.Any(Has))
            {
                context.ReportDiagnostic(Diagnostic.Create(Kept, call.Syntax.GetLocation(), NameOf(call.TargetMethod.TypeArguments.First(Has)), $"'{call.TargetMethod.Name}' takes anything, and may keep it. Give it to what takes an Exchange, or {Take}"));
                return;
            }

            if (!IsWaitedFor(call.Type) || WhatGoes(call, context.CancellationToken) is not { } name || IsAwaited(call) || IsOfTheGenerator(call))
                return;
            context.ReportDiagnostic(Diagnostic.Create(Alone, call.Syntax.GetLocation(), name, $"await it where it is called, or {Take}"));
        }

        private static bool IsWaitedFor(ITypeSymbol? type) => type is { Name: "Task" or "ValueTask", ContainingNamespace: { Name: "Tasks", ContainingNamespace: { Name: "Threading", ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true } } } };

        /// <summary>What a call has that is of a request: what it is called on, what it is given, or what the function has already.</summary>
        private string? WhatGoes(IInvocationOperation call, CancellationToken cancel)
        {
            if (call.Instance is { } instance && Is(instance.Type))
                return instance.Syntax.ToString();
            foreach (IArgumentOperation argument in call.Arguments)
            {
                IOperation value = argument.Value;
                while (value is IConversionOperation conversion)
                    value = conversion.Operand;
                if (Has(value.Type))
                    return value.Syntax.ToString();
            }

            return call.TargetMethod.MethodKind == MethodKind.LocalFunction ? WhatHas(call.TargetMethod, call.SemanticModel, cancel) : null;
        }

        /// <summary>Whether a call is awaited there, or given back to whoever called: that one is held to wait for it. Which of two calls it is may depend.</summary>
        private static bool IsAwaited(IInvocationOperation call)
        {
            for (IOperation from = call, at = call.Parent!; at is not null; from = at, at = at.Parent!)
            {
                switch (at)
                {
                    case IAwaitOperation or IReturnOperation:
                        return true;
                    case IInvocationOperation { TargetMethod.Name: "ConfigureAwait" or "AsTask" or "Preserve" } same when same.Instance == from:
                    case IConversionOperation or IParenthesizedOperation or ISwitchExpressionArmOperation or ISwitchExpressionOperation or ICoalesceOperation:
                    case IObjectCreationOperation made when IsWaitedFor(made.Type): // new ValueTask(task)
                    case IArgumentOperation { Parent: IObjectCreationOperation of } when IsWaitedFor(of.Type):
                        continue;
                    case IConditionalOperation condition when condition.Condition != from && condition.Type is not null:
                        continue;
                    default:
                        return false;
                }
            }

            return false;
        }

        /// <summary><c>app.MapGet("/", x => Slowly(x))</c> is what EVHTTP003 is about, which says it better.</summary>
        private static bool IsOfTheGenerator(IInvocationOperation call) =>
            call.Parent is IExpressionStatementOperation { Parent: IBlockOperation { Parent: IAnonymousFunctionOperation { Syntax: LambdaExpressionSyntax { ExpressionBody: not null } } lambda } }
            && lambda.Parent is IDelegateCreationOperation { Parent: IArgumentOperation { Parent: IInvocationOperation { TargetMethod.ContainingType: { Name: "Routes", ContainingNamespace: { Name: "Http", ContainingNamespace.Name: "Evariops" } } } } };
    }
}
