using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;

namespace Evariops.Http.SourceGeneration;

/// <summary>What is wrong with a handler, and where. It holds nothing of the compilation, which would be kept in memory with it.</summary>
internal sealed record Problem(DiagnosticDescriptor Rule, string File, TextSpan Span, LinePositionSpan Lines, string What, string Why)
{
    public static Problem At(DiagnosticDescriptor rule, SyntaxNode node, string what, string why = "")
    {
        FileLinePositionSpan lines = node.SyntaxTree.GetLineSpan(node.Span);
        return new(rule, node.SyntaxTree.FilePath, node.Span, lines.Span, what, why);
    }

    public Diagnostic ToDiagnostic() => Diagnostic.Create(Rule, Location.Create(File, Span, Lines), What, Why);

    private static DiagnosticDescriptor Rule_(string id, string title, string message, DiagnosticSeverity severity) => new(id, title, message, "Evariops.Http", severity, isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor
        Parameter = Rule_("EVHTTP001", "A parameter of a handler cannot be given", "The handler cannot be given '{0}': {1}", DiagnosticSeverity.Error),
        Result = Rule_("EVHTTP002", "The result of a handler cannot be sent", "A '{0}' cannot be sent as a response: {1}", DiagnosticSeverity.Error),
        NotAwaited = Rule_("EVHTTP003", "Nobody waits for a handler", "Nobody waits for this '{0}', and the request ends before it: write 'async {1} => await ...'", DiagnosticSeverity.Error),
        Lost = Rule_("EVHTTP004", "The result of a handler is lost", "Nobody gets this '{0}': write '(Exchange {1}) => ...' for it to be the response", DiagnosticSeverity.Warning),
        Unknown = Rule_("EVHTTP005", "What a handler takes is not known", "What the handler takes is not known here: {1}", DiagnosticSeverity.Error),
        Unused = Rule_("EVHTTP006", "A handler does not take a parameter of its path", "The path has '{0}', and the handler does not take it", DiagnosticSeverity.Warning);
}
