; https://github.com/dotnet/roslyn-analyzers/blob/main/src/Microsoft.CodeAnalysis.Analyzers/ReleaseTrackingAnalyzers.Help.md

### New Rules

Rule ID   | Category       | Severity | Notes
----------|----------------|----------|---------------------------------------------------
EVHTTP001 | Evariops.Http  | Error    | A parameter of a handler cannot be given
EVHTTP002 | Evariops.Http  | Error    | The result of a handler cannot be sent
EVHTTP003 | Evariops.Http  | Error    | Nobody waits for a handler
EVHTTP004 | Evariops.Http  | Warning  | The result of a handler is lost
EVHTTP005 | Evariops.Http  | Error    | What a handler takes is not known
EVHTTP006 | Evariops.Http  | Warning  | A handler does not take a parameter of its path
EVHTTP007 | Evariops.Http  | Error    | What is of a request is kept beyond its handler
EVHTTP008 | Evariops.Http  | Error    | Nobody waits for a call that has a request
