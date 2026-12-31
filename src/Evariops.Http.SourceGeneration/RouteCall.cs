using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

namespace Evariops.Http.SourceGeneration;

/// <summary>A call that adds a route: the code of its handler, when there is one to write, and what is wrong with it.</summary>
/// <param name="Code">The method that takes the place of the call, whose number is <see cref="Number"/>.</param>
/// <param name="Problems">What is wrong.</param>
internal sealed record RouteCall(string? Code, EquatableArray<Problem> Problems)
{
    /// <summary>What stands for the number of the method.</summary>
    public const string Number = "\u0001";

    private static readonly SymbolDisplayFormat s_full = SymbolDisplayFormat.FullyQualifiedFormat.AddMiscellaneousOptions(SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier);

    public static bool IsName(string name) => name is "Map" or "MapGet" or "MapPost" or "MapPut" or "MapDelete" or "MapPatch" or "MapWebSocket";

    /// <summary>Null when the call is another's, or has nothing for us to do.</summary>
    public static RouteCall? Read(InvocationExpressionSyntax syntax, SemanticModel model, CancellationToken cancel)
    {
        if (model.GetOperation(syntax, cancel) is not IInvocationOperation call || !IsOurs(call.TargetMethod.ContainingType, "Routes") || call.Arguments.FirstOrDefault(static a => a.Parameter?.Name == "handler") is not { } handler)
            return null;
        if (handler.Parameter!.Type.SpecialType != SpecialType.System_Delegate)
            return handler.Parameter.Type.Name == "Action" && FindLost(handler, model, cancel) is { } lost ? new RouteCall(null, new([lost])) : null;
        return new HandlerWriter(call, syntax, handler, model, cancel).Write();
    }

    /// <summary>
    /// What <c>x => Answer(x)</c> returns, when nobody gets it. C# takes this lambda for one that returns nothing, whatever that method returns: a <see cref="Task"/> would go on alone.
    /// </summary>
    private static Problem? FindLost(IArgumentOperation handler, SemanticModel model, CancellationToken cancel)
    {
        if (handler.Value is not IDelegateCreationOperation { Target: IAnonymousFunctionOperation { Symbol: var symbol, Syntax: LambdaExpressionSyntax { ExpressionBody: { } body } } })
            return null;
        if (body is not (InvocationExpressionSyntax or BaseObjectCreationExpressionSyntax or ConditionalAccessExpressionSyntax) || model.GetTypeInfo(body, cancel).Type is not { SpecialType: not SpecialType.System_Void } type || type.TypeKind == TypeKind.Error)
            return null;
        bool isAwaited = type.GetMembers("GetAwaiter").Any(static m => m is IMethodSymbol { Parameters.Length: 0 }) || type.BaseType is { Name: "Task" };
        return Problem.At(isAwaited ? Problem.NotAwaited : Problem.Lost, body, type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat), symbol.Parameters[0].Name);
    }

    private static bool IsOurs(ITypeSymbol? type, string name) => IsOf(type, name, "Evariops", "Http");

    private static bool IsOf(ITypeSymbol? type, string name, params string[] @namespace)
    {
        if (type is null || type.Name != name)
            return false;
        INamespaceSymbol? at = type.ContainingNamespace;
        for (int i = @namespace.Length - 1; i >= 0; i--, at = at.ContainingNamespace)
        {
            if (at is null || at.Name != @namespace[i])
                return false;
        }

        return at is { IsGlobalNamespace: true };
    }

    /// <summary>Writes the handler of one call.</summary>
    private sealed class HandlerWriter(IInvocationOperation call, InvocationExpressionSyntax syntax, IArgumentOperation handler, SemanticModel model, CancellationToken cancel)
    {
        private const string Bytes = "global::System.ReadOnlySpan<byte>", Context = "global::Evariops.Http.WebSockets.WebSocketAcceptContext?", Return = "\u0002"; // the last stands for what the method returns, once that is known

        private readonly List<Problem> _problems = [];
        private readonly StringBuilder _body = new(), _reads = new(); // the body first: nothing of a span goes over what is waited for
        private readonly string? _path = call.Arguments.FirstOrDefault(static a => a.Parameter?.Name == "path")?.Value.ConstantValue is { HasValue: true, Value: string path } ? path : null;
        private readonly bool _isSocket = call.TargetMethod.Name == "MapWebSocket";
        private bool _hasBody, _hasSocket;
        private readonly HashSet<string> _taken = new(StringComparer.OrdinalIgnoreCase);

        public RouteCall Write()
        {
            IMethodSymbol? method = MethodOf(handler.Value, out ITypeSymbol? type);
            if (method is null)
            {
                _problems.Add(Problem.At(Problem.Unknown, handler.Syntax, "", "it is a delegate of any type. Write the lambda or the method in the call itself"));
                return Done(null);
            }

            string[] arguments = [.. method.Parameters.Select(Read)];
            if (!method.Parameters.Any(static p => IsOurs(p.Type, "Exchange")))
                TellUnused();
            string served = $"serves({string.Join(", ", arguments)})";
            string? answer = _isSocket ? Speak(method, served) : null;
            bool isAsync = _isSocket;
            if (!_isSocket)
                answer = Answer(method, served, out isAsync);
            if (_problems.Any(static p => p.Rule.DefaultSeverity == DiagnosticSeverity.Error) || answer is null || model.GetInterceptableLocation(syntax, cancel) is not { } place)
                return Done(null);

            // The lambda's own type may have no name: that of another lambda of the same form is the same
            string itself = type is { CanBeReferencedByName: true } ? $"({type.ToDisplayString(s_full)})handler" : $"Reading.As(handler, static {TypeOf(method.ReturnType)} ({string.Join(", ", method.Parameters.Select(Form))}) => throw null!)";
            string verb = call.TargetMethod.Name == "Map" ? "global::Evariops.Http.Verb verb, " : "", name = call.TargetMethod.Name, context = _isSocket ? $", {Context} context" : "";
            string body = _body.Append(_reads).Replace(Return, isAsync ? "return;" : "return default;").ToString();
            return Done($$"""
                        /// <summary>{{Comment($"{name}(\"{_path ?? "..."}\"), {place.GetDisplayLocation()}")}}</summary>
                        {{place.GetInterceptsLocationAttributeSyntax()}}
                        public static TRoutes {{name}}{{Number}}<TRoutes>(this TRoutes routes, {{verb}}string path, global::System.Delegate handler{{context}}) where TRoutes : global::Evariops.Http.IRoutes
                        {
                            var serves = {{itself}};
                            return global::Evariops.Http.Routes.{{(_isSocket ? "MapGet" : name)}}(routes, {{(verb.Length > 0 ? "verb, " : "")}}path, (global::Evariops.Http.Handler)({{(isAsync ? "async " : "")}}exchange =>
                            {
                {{body}}                {{answer}}
                {{(isAsync ? "" : "                return default;\n")}}            }));
                        }

                """);
        }

        private RouteCall Done(string? code) => new(code, new([.. _problems]));

        private static string Comment(string text) => text.Replace("&", "&amp;").Replace("<", "&lt;").Replace("\n", " ").Replace("\r", " ");

        /// <summary>What the handler is, and the type of the delegate that was made of it.</summary>
        private static IMethodSymbol? MethodOf(IOperation value, out ITypeSymbol? type)
        {
            while (value is IConversionOperation conversion)
                value = conversion.Operand;
            type = value.Type;
            return value switch
            {
                IDelegateCreationOperation { Target: IAnonymousFunctionOperation lambda } => lambda.Symbol,
                IDelegateCreationOperation { Target: IMethodReferenceOperation reference } => reference.Method,
                _ => (type as INamedTypeSymbol)?.DelegateInvokeMethod,
            };
        }

        private string TypeOf(ITypeSymbol type) => type.SpecialType == SpecialType.System_Void ? "void" : type.ToDisplayString(s_full);

        private string Form(IParameterSymbol parameter, int index) => $"{TypeOf(parameter.Type)} a{index}{(parameter.HasExplicitDefaultValue ? " = " + DefaultOf(parameter) : "")}";

        private static string DefaultOf(IParameterSymbol parameter)
        {
            if (parameter.ExplicitDefaultValue is not { } value)
                return "default";
            string text = value switch
            {
                double.NaN => "double.NaN",
                double.PositiveInfinity => "double.PositiveInfinity",
                double.NegativeInfinity => "double.NegativeInfinity",
                float.NaN => "float.NaN",
                float.PositiveInfinity => "float.PositiveInfinity",
                float.NegativeInfinity => "float.NegativeInfinity",
                double number => number.ToString("R", System.Globalization.CultureInfo.InvariantCulture) + "D",
                float number => number.ToString("R", System.Globalization.CultureInfo.InvariantCulture) + "F",
                decimal number => number.ToString(System.Globalization.CultureInfo.InvariantCulture) + "M",
                _ => SymbolDisplay.FormatPrimitive(value, quoteStrings: true, useHexadecimalNumbers: false)!,
            };
            ITypeSymbol type = Underlying(parameter.Type) ?? parameter.Type;
            return type.TypeKind == TypeKind.Enum || type.SpecialType is not (SpecialType.System_String or SpecialType.System_Boolean) ? $"({type.ToDisplayString(s_full)})({text})" : text;
        }

        private static ITypeSymbol? Underlying(ITypeSymbol type) => type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullable ? nullable.TypeArguments[0] : null;

        // ---- What it takes --------------------------------------------------------------------------------------

        /// <summary>Writes how a parameter is read, and gives what the handler is given.</summary>
        private string Read(IParameterSymbol parameter, int index)
        {
            if (IsOurs(parameter.Type, "Exchange") && parameter.RefKind == RefKind.None && !_isSocket)
                return "exchange";
            if (IsSocket(parameter.Type) && parameter.RefKind == RefKind.None && _isSocket)
            {
                _hasSocket = true;
                return "socket";
            }

            if (IsOf(parameter.Type, "CancellationToken", "System", "Threading") && parameter.RefKind == RefKind.None)
                return "exchange.ClientLeft";

            string argument = "a" + index, text = "t" + index;
            ITypeSymbol type = Underlying(parameter.Type) ?? parameter.Type;
            string full = type.WithNullableAnnotation(NullableAnnotation.NotAnnotated).ToDisplayString(s_full);
            bool isOptional = parameter.HasExplicitDefaultValue || Underlying(parameter.Type) is not null || (parameter.Type.IsReferenceType && parameter.Type.NullableAnnotation != NullableAnnotation.NotAnnotated);
            Source? source = SourceOf(parameter);
            if (WhyNot(parameter, type, source) is { } why)
            {
                _problems.Add(Problem.At(Problem.Parameter, parameter.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax(cancel) is { } declared && declared.SyntaxTree == syntax.SyntaxTree ? declared : handler.Syntax,
                    $"{parameter.Type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)} {parameter.Name}", why));
                return argument;
            }

            if (ManyOf(type) is { } one)
            {
                ReadMany(parameter, one, argument, index, isOptional);
                return argument;
            }

            if (JsonOf(type, out bool isList) is { } item)
            {
                _hasBody = true;

                // A value that may not be null is one that a client has to send
                string read = $"await exchange.Request.{(isList ? "ReadJsonArrayAsync" : "ReadJsonAsync")}<{item.WithNullableAnnotation(NullableAnnotation.NotAnnotated).ToDisplayString(s_full)}>().ConfigureAwait(false)";
                Line($"var {argument} = {read};", _body);
                if (!isOptional && type.IsReferenceType)
                    Line($"if ({argument} is null) {Refuse("The body is missing, or null.")}", _body);
                return isList ? argument + "!" : argument; // an element that is null is the handler's to see
            }

            (string? parsed, string value) = Parsing(type, text, "v" + index);
            string? ofPath = _path is null || source is not null ? null : NamesOf(_path).FirstOrDefault(n => string.Equals(n, parameter.Name, StringComparison.OrdinalIgnoreCase));
            string name = SymbolDisplay.FormatLiteral(source?.Name ?? ofPath ?? parameter.Name, quote: true) + "u8";
            if (ofPath is not null)
                _taken.Add(ofPath);
            string? get = ofPath is not null ? "exchange.Request.TryGetParameter" : _path is not null && source is null && IsWhole(call.Arguments.FirstOrDefault(static a => a.Parameter?.Name == "routes")?.Value) ? "exchange.Request.TryGetQuery" : null;
            string find = source is not null ? $"exchange.Request.TryGet{(source.IsCookie ? "Cookie" : "Header")}({name}, out {Bytes} {text})" : get is null ? $"Reading.TryFind(exchange, {name}, out {Bytes} {text})" : $"{get}({name}, out {Bytes} {text})";

            // The exchange reads what .NET reads from UTF-8, and has a faster way for whole numbers
            string where = ofPath is not null ? "path" : get is not null ? "query" : "request";
            string? what = WhatIs(type);
            string has = $"'{ofPath ?? parameter.Name}', in the {where}, {(what is null ? "is not valid" : "has to be " + what)}.";
            string needs = $"The {where} needs {(what is null && parsed is not null ? "a valid " : "")}'{parameter.Name}'{(what is null ? "" : ": " + what)}.";
            if (source is not null)
            {
                string kind = source.IsCookie ? "cookie" : "header";
                has = $"The {kind} '{source.Name}' {(what is null ? "is not valid" : "has to be " + what)}.";
                needs = $"The request needs {(what is null && parsed is not null ? "a valid" : "the")} {kind} '{source.Name}'{(what is null ? "" : ": " + what)}.";
            }

            string? whole = get is not null && !IsText(type) && type.TypeKind != TypeKind.Enum && Is(type, "IUtf8SpanParsable") ? $"{get}({name}, out {full} v{index})" : null;
            if (ofPath is not null || !isOptional)
            {
                Line($"if (!{whole ?? find + (parsed is null ? "" : " || !" + parsed)}) {Refuse(ofPath is not null ? has : needs)}");
                Line($"{TypeOf(parameter.Type)} {argument} = {value};");
                return argument;
            }

            Line($"{TypeOf(parameter.Type)} {argument} = {(parameter.HasExplicitDefaultValue ? DefaultOf(parameter) : "default")};");
            if (whole is not null)
            {
                Line($"if ({whole}) {argument} = {value};");
                Line($"else if ({find}) {Refuse(has)}");
                return argument;
            }

            Line($"if ({find})");
            Line("{");
            if (parsed is not null)
                Line($"    if (!{parsed}) {Refuse(has)}");
            Line($"    {argument} = {value};");
            Line("}");
            return argument;
        }

        /// <summary>What makes a value of a text, if it is not one itself, and what that value is then.</summary>
        private static (string? Parsed, string Value) Parsing(ITypeSymbol type, string text, string into)
        {
            string full = type.WithNullableAnnotation(NullableAnnotation.NotAnnotated).ToDisplayString(s_full);
            string? parsed = IsText(type) ? null : type.TypeKind == TypeKind.Enum
                ? $"Reading.TryParseEnum<{full}>({text}, {(type.GetAttributes().Any(static a => IsOf(a.AttributeClass, "FlagsAttribute", "System")) ? "true" : "false")}, out var {into})"
                : $"Reading.{(Is(type, "IUtf8SpanParsable") ? "TryParse" : "TryParseText")}<{full}>({text}, out var {into})";
            return (parsed, parsed is not null ? into : type.SpecialType == SpecialType.System_String ? $"global::System.Text.Encoding.UTF8.GetString({text})" : text);
        }

        /// <summary>The type of the values, when a parameter takes all those that the query has under its name: <c>string[] tag</c>. Bytes are no such values, but one.</summary>
        private static ITypeSymbol? ManyOf(ITypeSymbol type) => type is IArrayTypeSymbol { Rank: 1, ElementType: { SpecialType: not SpecialType.System_Byte } one } && JsonOf(type, out _) is null && IsOfText(one) ? one : null;

        /// <summary>All the values of the query that have the name of a parameter. There may be none: it is an array of none then, or null for one that may be.</summary>
        private void ReadMany(IParameterSymbol parameter, ITypeSymbol one, string argument, int index, bool isOptional)
        {
            string text = "t" + index, list = "l" + index, name = SymbolDisplay.FormatLiteral(parameter.Name, quote: true) + "u8";
            (string? parsed, string value) = Parsing(one, text, "v" + index);
            Line($"global::System.Collections.Generic.List<{TypeOf(one)}>? {list} = null;");
            Line($"foreach ({Bytes} {text} in exchange.Request.GetQueryValues({name}))");
            Line("{");
            if (parsed is not null)
                Line($"    if (!{parsed}) {Refuse($"Each '{parameter.Name}', in the query, {(WhatIs(one) is { } what ? "has to be " + what : "has to be valid")}.")}");
            Line($"    ({list} ??= new()).Add({value});");
            Line("}");
            Line($"{TypeOf(parameter.Type)} {argument} = {list}?.ToArray(){(isOptional ? "" : " ?? []")};");
        }

        /// <summary>Tells the client what it has to send, by the names that it knows. What it sent is not told: it has that.</summary>
        private static string Refuse(string why) => $"{{ exchange.Response.Problem(400, {SymbolDisplay.FormatLiteral(why, quote: true)}); {Return} }}";

        /// <summary>What a text has to be, for whoever writes a client. Null when that is not known here.</summary>
        private static string? WhatIs(ITypeSymbol type)
        {
            const int MostNames = 20;
            if (type.TypeKind == TypeKind.Enum)
            {
                string[] names = [.. type.GetMembers().OfType<IFieldSymbol>().Where(static f => f.HasConstantValue).Select(static f => f.Name)];
                return names.Length is 0 or > MostNames ? null : $"one of {string.Join(", ", names)}{(type.GetAttributes().Any(static a => IsOf(a.AttributeClass, "FlagsAttribute", "System")) ? ", or several with commas between them" : "")}";
            }

            return type.SpecialType switch
            {
                SpecialType.System_Boolean => "true or false",
                SpecialType.System_Char => "one character",
                SpecialType.System_SByte => Whole(sbyte.MinValue, sbyte.MaxValue),
                SpecialType.System_Byte => Whole(byte.MinValue, byte.MaxValue),
                SpecialType.System_Int16 => Whole(short.MinValue, short.MaxValue),
                SpecialType.System_UInt16 => Whole(ushort.MinValue, ushort.MaxValue),
                SpecialType.System_Int32 => Whole(int.MinValue, int.MaxValue),
                SpecialType.System_UInt32 => Whole(uint.MinValue, uint.MaxValue),
                SpecialType.System_Int64 => Whole(long.MinValue, long.MaxValue),
                SpecialType.System_UInt64 => Whole(ulong.MinValue, ulong.MaxValue),
                SpecialType.System_Single or SpecialType.System_Double or SpecialType.System_Decimal => "a number",
                _ when IsOf(type, "Guid", "System") => "a UUID",
                _ when IsOf(type, "DateOnly", "System") => "a date, as 2026-12-31",
                _ when IsOf(type, "TimeOnly", "System") => "a time, as 23:59:59",
                _ when IsOf(type, "DateTime", "System") || IsOf(type, "DateTimeOffset", "System") => "a date and its time, as 2026-12-31T23:59:59Z",
                _ => null,
            };

            static string Whole(object least, object most) => string.Format(System.Globalization.CultureInfo.InvariantCulture, "a whole number from {0} to {1}", least, most);
        }

        private void Line(string text) => Line(text, _reads);

        private static void Line(string text, StringBuilder into) => into.Append("                ").Append(text).Append('\n');

        private static bool IsText(ITypeSymbol type) => type.SpecialType == SpecialType.System_String || IsBytes(type);

        /// <summary>Whether a text can be made a value of this type.</summary>
        private static bool IsOfText(ITypeSymbol type) => IsText(type) || type.TypeKind == TypeKind.Enum || Is(type, "IUtf8SpanParsable") || Is(type, "IParsable");

        private static bool IsBytes(ITypeSymbol type) => IsOf(type, "ReadOnlySpan", "System") && IsOfBytes(type);

        private static bool IsOfBytes(ITypeSymbol type) => type is INamedTypeSymbol { TypeArguments: { Length: 1 } of } && of[0].SpecialType == SpecialType.System_Byte;

        private static bool Is(ITypeSymbol type, string parsable) => type.AllInterfaces.Any(i => i.TypeArguments.Length == 1 && IsOf(i, parsable, "System") && SymbolEqualityComparer.Default.Equals(i.TypeArguments[0], type));

        /// <summary>
        /// The type of the values, when a type is one of JSON, or a list of them: one that Evariops.Formats.SimdJson has the code for, or will have, for its own generator runs beside this one.
        /// </summary>
        private static ITypeSymbol? JsonOf(ITypeSymbol type, out bool isList)
        {
            isList = false;
            if (IsOfJson(type))
                return type;
            isList = true;
            ITypeSymbol? item = type is IArrayTypeSymbol { Rank: 1 } array ? array.ElementType
                : type.OriginalDefinition.SpecialType == SpecialType.System_Collections_Generic_IEnumerable_T ? ((INamedTypeSymbol)type).TypeArguments[0]
                : type.AllInterfaces.FirstOrDefault(static i => i.OriginalDefinition.SpecialType == SpecialType.System_Collections_Generic_IEnumerable_T)?.TypeArguments[0];
            return item is not null && IsOfJson(item) ? item : null;
        }

        private static bool IsOfJson(ITypeSymbol type) =>
            type.GetAttributes().Any(static a => IsOf(a.AttributeClass, "SimdJsonSerializableAttribute", "Evariops", "Formats", "SimdJson"))
            || type.AllInterfaces.Any(i => i.TypeArguments.Length == 1 && IsOf(i, "ISimdJsonSerializable", "Evariops", "Formats", "SimdJson") && SymbolEqualityComparer.Default.Equals(i.TypeArguments[0], type));

        /// <summary>Whether the whole path is in the call: a group has the beginning of its own.</summary>
        private static bool IsWhole(IOperation? routes)
        {
            while (routes is IConversionOperation conversion)
                routes = conversion.Operand;
            return IsOurs(routes?.Type, "HttpServer") || IsOurs(routes?.Type, "Router");
        }

        /// <summary>A field of the request, or a cookie, that a parameter asks for by an attribute.</summary>
        private sealed record Source(string Name, bool IsCookie);

        private static Source? SourceOf(IParameterSymbol parameter)
        {
            foreach (AttributeData attribute in parameter.GetAttributes())
            {
                bool isCookie = IsOurs(attribute.AttributeClass, "FromCookieAttribute");
                if (isCookie || IsOurs(attribute.AttributeClass, "FromHeaderAttribute"))
                    return new Source(attribute.ConstructorArguments.FirstOrDefault().Value as string ?? parameter.Name, isCookie);
            }

            return null;
        }

        /// <summary>Whether a field or a cookie may have this name (RFC 9110, 5.6.2).</summary>
        private static bool IsToken(string name) => name.Length > 0 && name.All(static c => c is > ' ' and <= '~' && "\"(),/:;<=>?@[\\]{}".IndexOf(c) < 0);

        /// <summary>Why a parameter cannot be given, or null.</summary>
        private string? WhyNot(IParameterSymbol parameter, ITypeSymbol type, Source? source)
        {
            if (parameter.RefKind != RefKind.None || parameter.IsParams)
                return "it is no plain parameter";
            if (IsSocket(type))
                return "MapWebSocket is what gives it";
            if (_isSocket && IsOurs(type, "Exchange"))
                return "its request is over once there is a WebSocket. Take what you need of it by other parameters: a string, a [FromHeader], a [FromCookie]";
            if (_isSocket && IsBytes(type))
                return "it is the memory of the request, that is over once there is a WebSocket. Take a string";
            if (!IsNameable(type))
                return "generated code cannot name its type, which is private, of its file alone or generic";
            if (source is not null && !IsToken(source.Name))
                return $"no {(source.IsCookie ? "cookie" : "header")} is named '{source.Name}'";
            if (source is not null && ManyOf(type) is not null)
                return source.IsCookie ? "a cookie is one value" : "a header is one text, whose lines have commas between them when there are several";
            if (source is not null && !IsText(type) && JsonOf(type, out _) is not null)
                return "a header and a cookie are texts, and this is a type of JSON, which is the body of a request";
            if (JsonOf(type, out bool isList) is not null)
            {
                return parameter.HasExplicitDefaultValue ? "a value in JSON has no default one: it may be null instead"
                    : isList && type is not IArrayTypeSymbol ? "a list in JSON is an array here"
                    : _isSocket || call.TargetMethod.Name == "MapGet" ? "it is the body of the request, that a GET has not"
                    : _hasBody ? "a request has one body, which another parameter is"
                    : null;
            }

            if (ManyOf(type) is not null && _path is not null && NamesOf(_path).Any(n => string.Equals(n, parameter.Name, StringComparison.OrdinalIgnoreCase)))
            {
                _taken.Add(parameter.Name); // that is said once
                return "a parameter of the path is one value, and an array takes those of the query";
            }

            if (!IsOfText(type) && ManyOf(type) is null)
                return "a parameter is the Exchange, a CancellationToken, or something that a text can be: a string, a number, an enum, an IParsable; or an array of those, for all that the query has of that name; or a type of JSON, marked [SimdJsonSerializable], or an array of them. Take the Exchange, and read it from there";
            if (parameter.Name.Length == 0 || parameter.ContainingSymbol.ContainingType is { Name: "Func" or "Action" } of && IsOf(of, of.Name, "System"))
                return "it is found by its name, that this type of delegate does not have. Write the lambda or the method in the call itself";
            return null;
        }

        private bool IsNameable(ITypeSymbol type) => type switch
        {
            IArrayTypeSymbol array => IsNameable(array.ElementType),
            INamedTypeSymbol named => !named.IsFileLocal && !named.IsAnonymousType && (named.ContainingType is null || IsNameable(named.ContainingType)) && named.TypeArguments.All(IsNameable) && model.Compilation.IsSymbolAccessibleWithin(named, model.Compilation.Assembly),
            _ => false,
        };

        private static IEnumerable<string> NamesOf(string path)
        {
            for (int at = path.IndexOf('{'); at >= 0; at = path.IndexOf('{', at + 1))
            {
                int end = path.IndexOf('}', at);
                if (end < 0)
                    yield break;
                yield return path.Substring(at + 1, end - at - 1).TrimStart('*');
            }
        }

        private void TellUnused()
        {
            if (_path is null)
                return;
            foreach (string name in NamesOf(_path))
            {
                if (!_taken.Contains(name))
                    _problems.Add(Problem.At(Problem.Unused, handler.Syntax, name));
            }
        }

        // ---- What it gives --------------------------------------------------------------------------------------

        /// <summary>
        /// Whether a handler may return null, as far as C# knows: it says so of the type that a method, a delegate or a lambda tells, and of each value that another lambda returns. Where nobody knows, as in a project
        /// that does not have it look for nulls, it may.
        /// </summary>
        private bool MayBeNull(IMethodSymbol method, ITypeSymbol type)
        {
            ITypeSymbol whole = ValueOf(type) ?? type;
            if (whole.IsValueType)
                return true; // it has no null, or is there to have one
            IOperation value = handler.Value;
            while (value is IConversionOperation conversion)
                value = conversion.Operand;
            if (value is not IDelegateCreationOperation { Target: IAnonymousFunctionOperation { Syntax: AnonymousFunctionExpressionSyntax lambda } } || lambda is ParenthesizedLambdaExpressionSyntax { ReturnType: not null })
                return whole.NullableAnnotation != NullableAnnotation.NotAnnotated;
            IEnumerable<ExpressionSyntax> returned = lambda.ExpressionBody is { } body ? [body]
                : lambda.Block!.DescendantNodes(static n => n is not (AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax)).OfType<ReturnStatementSyntax>().Select(static r => r.Expression).OfType<ExpressionSyntax>();
            return returned.Any(e =>
            {
                TypeInfo its = model.GetTypeInfo(e, cancel);
                bool isTask = method.IsAsync ? false : !SymbolEqualityComparer.Default.Equals(method.ReturnType, type); // a lambda that hands on the task of another method: it is for that one to say
                ITypeSymbol? given = isTask ? (its.Type as INamedTypeSymbol)?.TypeArguments.FirstOrDefault() : its.Type;
                if (IsReply(given))
                    return ValueOf(given) is { IsValueType: false } value && (value.NullableAnnotation != NullableAnnotation.NotAnnotated || IsMadeOfUnknown(e));
                return isTask ? given?.NullableAnnotation != NullableAnnotation.NotAnnotated
                    : its.Nullability.FlowState != NullableFlowState.NotNull || IsOfUnknown(e);
            });
        }

        /// <summary>The same, of what a reply is made of: <c>Reply.Ok(value)</c>.</summary>
        private bool IsMadeOfUnknown(ExpressionSyntax reply) => model.GetOperation(reply, cancel) is IInvocationOperation made && IsReply(made.TargetMethod.ContainingType)
            && made.Arguments.FirstOrDefault(static a => a.Parameter?.Name == "value")?.Value.Syntax is ExpressionSyntax value && IsOfUnknown(value);

        private static bool IsReply(ITypeSymbol? type) => IsOurs(type, "Reply");

        /// <summary>What the value of a <c>Reply&lt;T></c> is. Null, for any other type.</summary>
        private static ITypeSymbol? ValueOf(ITypeSymbol? type) => IsReply(type) && type is INamedTypeSymbol { TypeArguments: { Length: 1 } values } ? values[0] : null;

        /// <summary>Whether a value comes from a member whose code does not say if it may be null. C# takes such a one for never null, and warns of nothing.</summary>
        private bool IsOfUnknown(ExpressionSyntax value)
        {
            while (value is ParenthesizedExpressionSyntax inside)
                value = inside.Expression;
            bool isAwaited = value is AwaitExpressionSyntax;
            if (value is AwaitExpressionSyntax awaited)
                value = awaited.Expression;
            if (value is not (InvocationExpressionSyntax or MemberAccessExpressionSyntax or ElementAccessExpressionSyntax or IdentifierNameSyntax))
                return false; // what is made here, as "a" + b, or is said not to be null, by a !
            ITypeSymbol? type = model.GetSymbolInfo(value, cancel).Symbol switch
            {
                IMethodSymbol { MethodKind: not MethodKind.Constructor } method => method.ReturnType,
                IPropertySymbol property => property.Type,
                IFieldSymbol field => field.Type,
                _ => null,
            };
            if (isAwaited)
                type = (type as INamedTypeSymbol)?.TypeArguments.FirstOrDefault();
            return type is { NullableAnnotation: NullableAnnotation.None };
        }

        private static bool IsSocket(ITypeSymbol type) => IsOf(type, "WebSocketLink", "Evariops", "Http", "WebSockets");

        /// <summary>What opens a WebSocket, once all that the handler takes of the request was read, and lasts as long as the handler. Null when that is not known.</summary>
        private string? Speak(IMethodSymbol method, string called)
        {
            if (!_hasSocket)
                _problems.Add(Problem.At(Problem.Parameter, handler.Syntax, "WebSocketLink", "it has no parameter for it, and speaks with nobody"));
            if (method.ReturnType is { Name: "Task" or "ValueTask" } type && IsOf(type, type.Name, "System", "Threading", "Tasks") && type is INamedTypeSymbol { TypeArguments.Length: 0 })
                return $"using var socket = exchange.AcceptWebSocket(context);\n                await {called}.ConfigureAwait(false);";
            _problems.Add(Problem.At(Problem.Result, handler.Syntax, method.ReturnType.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat), "a WebSocket has none, and lasts as long as its handler. Return a Task or a ValueTask"));
            return null;
        }

        /// <summary>What sends the result of a call, within a method that waits or not: it waits if its handler does, or for a body. Null when nothing can.</summary>
        private string? Answer(IMethodSymbol method, string called, out bool isAsync)
        {
            ITypeSymbol type = method.ReturnType;
            isAsync = type.Name is "Task" or "ValueTask" && IsOf(type, type.Name, "System", "Threading", "Tasks");
            if (isAsync)
                called = $"await {called}.ConfigureAwait(false)";
            bool isTask = isAsync;
            isAsync |= _body.Length > 0;
            if (type.SpecialType == SpecialType.System_Void || (isTask && type is INamedTypeSymbol { TypeArguments.Length: 0 }))
                return called + ";"; // the server does the rest
            if (isTask)
                type = ((INamedTypeSymbol)type).TypeArguments[0];
            string mayBeNull = MayBeNull(method, type) ? "true" : "false", begin = "";
            if (IsReply(type))
            {
                if (isTask)
                    called = $"({called})";
                if (ValueOf(type) is not { } its)
                    return isAsync ? $"await {called}.SendAsync(exchange).ConfigureAwait(false);" : $"return {called}.SendAsync(exchange);";
                begin = $"if (!{called}.TryBegin(exchange, out var value, out var sent)) {(isAsync ? "{ await sent.ConfigureAwait(false); return; }" : "return sent;")}\n                ";
                called = "value";
                type = its;
            }

            ITypeSymbol bare = Underlying(type) ?? type;
            if (IsBytes(bare))
                return $"exchange.Response.Text({called});";
            string? sending = bare switch
            {
                { SpecialType: SpecialType.System_String } => "Text",
                { SpecialType: SpecialType.System_Boolean } => "Bool",
                { SpecialType: >= SpecialType.System_SByte and <= SpecialType.System_UInt64 } => "Number",
                IArrayTypeSymbol { ElementType.SpecialType: SpecialType.System_Byte, Rank: 1 } => "Bytes",
                _ when IsOf(bare, "ReadOnlyMemory", "System") && IsOfBytes(bare) => "Bytes",
                _ => null,
            };
            if (sending is not null)
                return $"{begin}Sending.{sending}{(sending == "Number" ? $"<{bare.ToDisplayString(s_full)}>" : "")}(exchange, {called}, {mayBeNull});";
            if (JsonOf(bare, out bool isList) is { } item && IsNameable(item))
            {
                string name = item.WithNullableAnnotation(NullableAnnotation.NotAnnotated).ToDisplayString(s_full);
                return $"{begin}Sending.{(isList ? "List" : bare.IsValueType ? "Value" : "Object")}<{name}>(exchange, {called}, {mayBeNull});";
            }

            _problems.Add(Problem.At(Problem.Result, handler.Syntax, type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat),
                "a result is a text, bytes, a whole number, a bool, or a type of JSON, marked [SimdJsonSerializable] and seen from the whole project, or many of them; or a Reply of one of those. Take the Exchange, and respond by it"));
            return null;
        }
    }
}
