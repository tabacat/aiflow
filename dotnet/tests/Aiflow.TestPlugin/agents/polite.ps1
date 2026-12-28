[Console]::In.ReadToEnd() | Out-Null
if ([IO.File]::ReadAllText($env:AIFLOW_RESULT_FILE).Contains('rude')) {
    [Console]::Error.WriteLine('the answer is rude')
    exit 1
}
