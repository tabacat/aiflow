[Console]::InputEncoding = [Console]::OutputEncoding = New-Object System.Text.UTF8Encoding $false
"$env:AIFLOW_TOOL project=$env:AIFLOW_PROJECT task=$env:AIFLOW_TASK agent=$env:AIFLOW_AGENT"
[Console]::In.ReadToEnd()
