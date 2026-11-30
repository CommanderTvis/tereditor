; Unshipped analyzer release
; https://github.com/dotnet/roslyn-analyzers/blob/main/src/Microsoft.CodeAnalysis.Analyzers/ReleaseTrackingAnalyzers.Help.md

### New Rules

Rule ID | Category | Severity | Notes
--------|----------|----------|-------
TDT001 | Threading | Error | async void without an event-handler signature
TDT002 | Threading | Error | A suppression of a threading gate names no reason or covers too much
TDT003 | Threading | Error | A threading gate is turned off or lowered
TDT004 | Threading | Error | A banned symbol entry resolves to nothing
