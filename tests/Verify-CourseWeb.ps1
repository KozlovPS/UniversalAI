param([int]$Port = 5102, [int]$FakePort = 5103, [switch]$HoldForBrowser)
$ErrorActionPreference = 'Stop'
$projectRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$checkRoot = Join-Path $projectRoot ('.local/checks/course-web-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $checkRoot -Force | Out-Null
$baseUrl = "http://127.0.0.1:$Port"
$children = @()
function Start-TestProcess([string]$assembly, [int]$listenPort, [bool]$web) {
    $start = [Diagnostics.ProcessStartInfo]::new('dotnet')
    $start.UseShellExecute = $false; $start.CreateNoWindow = $true
    $start.RedirectStandardOutput = $true; $start.RedirectStandardError = $true
    $start.WorkingDirectory = Split-Path -Parent $assembly
    $start.ArgumentList.Add($assembly)
    if (!$web) { $start.ArgumentList.Add('--serve-fake') }
    $start.ArgumentList.Add('--urls'); $start.ArgumentList.Add("http://127.0.0.1:$listenPort")
    $start.Environment['ASPNETCORE_ENVIRONMENT'] = 'Production'
    $start.Environment['UNIVERSALAI_DATA_DIR'] = $checkRoot
    $start.Environment['UNIVERSALAI_Telegram__AutoStart'] = 'false'
    $start.Environment['UNIVERSALAI_SERVER_TOKEN'] = ''
    $null = $start.Environment.Remove('PROXYAPI_API_KEY')
    $null = $start.Environment.Remove('GIGACHAT_AUTH_KEY')
    $start.Environment['UNIVERSALAI_Providers__Default'] = 'ollama'
    $start.Environment['UNIVERSALAI_Providers__Profiles__1__BaseUrl'] = "http://127.0.0.1:$FakePort/v1"
    $start.Environment['UNIVERSALAI_Providers__Profiles__1__ApiKeyEnvironmentVariable'] = 'UNIVERSALAI_CHECKS_DISABLED_PROXY_KEY'
    $start.Environment['UNIVERSALAI_Providers__Profiles__2__BaseUrl'] = "http://127.0.0.1:$FakePort/v1"
    $start.Environment['UNIVERSALAI_Providers__Profiles__2__DefaultModel'] = 'fake-local'
    $start.Environment['UNIVERSALAI_Providers__Profiles__2__SupportsTools'] = 'true'
    $start.Environment['UNIVERSALAI_Logging__EventLog__LogLevel__Default'] = 'None'
    if (!$web) { $start.Environment['UNIVERSALAI_CHECKS_FAKE_DELAY_MS'] = '50' }
    $process = [Diagnostics.Process]::Start($start)
    return @{ Process = $process; Out = $process.StandardOutput.ReadToEndAsync(); Err = $process.StandardError.ReadToEndAsync() }
}
function Api([string]$path, [string]$method = 'Get', $body = $null) {
    $parameters = @{ Uri = "$baseUrl/api/$path"; Method = $method; TimeoutSec = 30 }
    if ($null -ne $body) { $parameters.Body = ConvertTo-Json $body -Depth 30; $parameters.ContentType = 'application/json; charset=utf-8' }
    Invoke-RestMethod @parameters
}
function Wait-Ready {
    for ($attempt = 0; $attempt -lt 100; $attempt++) {
        if ($children.Process.HasExited -contains $true) { throw 'Test server exited early.' }
        try { $null = Api 'health'; $null = Invoke-RestMethod "http://127.0.0.1:$FakePort/v1/models" -TimeoutSec 2; return }
        catch { Start-Sleep -Milliseconds 100 }
    }
    throw 'Test server did not become ready.'
}
try {
    $webAssembly = Join-Path $projectRoot 'src/UniversalAI.Web/bin/Debug/net10.0/UniversalAI.Web.dll'
    $children += Start-TestProcess (Join-Path $projectRoot 'tests/UniversalAI.Checks/bin/Debug/net10.0/UniversalAI.Checks.dll') $FakePort $false
    $children += Start-TestProcess $webAssembly $Port $true
    Wait-Ready
    $expected = @(1..30 | ForEach-Object { "day$_" })
    $definitions = Api 'benchmarks'
    if (($definitions.id -join ',') -ne ($expected -join ',')) { throw 'API benchmarks are not ordered numerically.' }
    $catalog = Invoke-WebRequest "$baseUrl/experiments"
    $options = [regex]::Matches($catalog.Content, '<option value="(day\d+)"').Groups | Where-Object Name -eq 1 | ForEach-Object Value
    if (($options -join ',') -ne ($expected -join ',')) { throw 'HTML selector order differs from API.' }
    $before = @(Api 'runs').Count
    foreach ($day in 1..30) {
        $page = Invoke-WebRequest "$baseUrl/experiments/day$day"
        $decoded = [Net.WebUtility]::HtmlDecode($page.Content)
        if (!$decoded.Contains("День $day.") -or !$decoded.Contains('Результат:') -or !$decoded.Contains('SHA256')) { throw "Missing full source preview day$day" }
        $page.Content | Set-Content (Join-Path $checkRoot "preview-day$day.html")
    }
    if (@(Api 'runs').Count -ne $before) { throw 'Preview created runs.' }
    function Send-Chat([int]$id, [string]$text) { Api "conversations/$id/messages" 'Post' @{ Content = $text } }
    $chat = Api 'conversations' 'Post' @{ Title = 'Поиск по руководству'; ProviderId = 'ollama'; Model = 'fake-rag'; AgentId = 'revit-manual' }
    $question = 'Что определяет высота образца стены?'
    $reply = Send-Chat $chat.id $question
    $history = Api "conversations/$($chat.id)/messages"
    if ($reply.response.content -ne 'Есть контекст' -or ($history.items | Where-Object role -eq 'user').content -ne $question) { throw 'RAG context or saved user message differs.' }
    $null = Api "conversations/$($chat.id)/settings" 'Put' @{ AgentId = 'revit-hybrid' }
    $embedded = 'Если наружную стену с вложенной стеной сначала изменить в размерах, а потом передвинуть, что станет с размерами и положением вложенной стены?'
    if ((Send-Chat $chat.id $embedded).response.content -ne 'Найден раздел') { throw 'Hybrid chat did not return the evidence for Q04.' }
    $null = Api "conversations/$($chat.id)/settings" 'Put' @{ AgentId = 'direct' }
    if ((Send-Chat $chat.id $question).response.content -ne 'Без контекста') { throw 'Direct mode still injects retrieval.' }
    $cited = Api 'conversations' 'Post' @{ Title = 'Проверка страницы'; ProviderId = 'ollama'; Model = 'fake-citations'; AgentId = 'revit-cited' }
    $quoted = (Send-Chat $cited.id $embedded).response.content
    $saved = (Api "conversations/$($cited.id)/messages").items
    if (!$quoted.Contains('стр. 262 PDF') -or !$quoted.Contains('walls-structure-006232') -or $saved[0].content -ne $embedded -or $saved[1].content -ne $quoted) { throw 'Verified citation or persisted history differs.' }
    $weak = Send-Chat $cited.id 'Rw(C;Ctr) стеклопакета — дБ?'
    if (!$weak.response.content.StartsWith('Не знаю.') -or !$weak.response.content.Contains('Уточните') -or $weak.modelCalls.Count -ne 0) { throw 'Weak-context guard called a model or omitted clarification.' }
    $dialog = Api 'conversations' 'Post' @{ Title = 'Память RAG'; ProviderId = 'ollama'; Model = 'fake-dialog'; AgentId = 'revit-dialog' }
    $null = Api "conversations/$($dialog.id)/settings" 'Put' @{ Modules = @{ Tasks = $true } }
    $null = Send-Chat $dialog.id '/task start Проверить поведение стен'
    $first = Send-Chat $dialog.id 'Как связаны вложенные стены с основной стеной?'
    if (!$first.response.content.Contains('стр. 262 PDF')) { throw 'Opening question did not use the dialogue agent with task memory enabled.' }
    $empty = Api 'conversations' 'Post' @{ ProviderId = 'ollama'; Model = 'fake-dialog'; AgentId = 'revit-dialog' }
    $ambiguous = Send-Chat $empty.id 'А если передвинуть основу?'
    if ($ambiguous.modelCalls.Count -ne 1 -or !$ambiguous.response.content.Contains('Уточните') -or !$ambiguous.response.content.Contains('подтверждённых цитат нет')) { throw 'Ambiguous question borrowed context from another chat.' }
    $conversation = Api 'conversations' 'Post' @{ Title = 'Перезапуск процесса'; ProviderId = 'ollama'; Model = 'fake-local'; AgentId = 'tools' }
    $null = Api "conversations/$($conversation.id)/settings" 'Put' @{ CompressionEnabled = $false }
    $null = Send-Chat $conversation.id 'Запомни код проекта МАЯК-731. Подтверди коротко.'
    $toolAnswer = Send-Chat $conversation.id 'Вычисли 17 * 19 через calculate. Верни только число.'
    if ($toolAnswer.response.content -ne '323' -or $toolAnswer.toolRounds -ne 1) { throw 'Tool before restart failed.' }
    $messages = Api "conversations/$($conversation.id)/messages"
    $oldWeb = $children[1]
    $oldWeb.Process.Kill($true); $oldWeb.Process.WaitForExit()
    [IO.File]::WriteAllText((Join-Path $checkRoot 'server-before-restart.log'), $oldWeb.Out.GetAwaiter().GetResult() + $oldWeb.Err.GetAwaiter().GetResult())
    $oldWeb.Process.Dispose()
    $children[1] = Start-TestProcess $webAssembly $Port $true
    Wait-Ready
    $restored = Api "conversations/$($conversation.id)/messages"
    $followup = Send-Chat $dialog.id 'А если передвинуть основу?'
    $dialogHistory = (Api "conversations/$($dialog.id)/messages").items
    if ($followup.modelCalls.Count -ne 2 -or !$followup.response.content.Contains('стр. 262 PDF') -or
            $dialogHistory[-2].content -ne 'А если передвинуть основу?' -or !$dialogHistory[-1].retrieval_question.Contains('Вложенные стены') -or
            $dialogHistory[0].role -ne 'assistant') { throw 'Restart lost the original question, its restored subject or the verified page.' }
    $recovered = Send-Chat $dialog.id 'А при изменении её размеров?'
    $recoveredMessage = (Api "conversations/$($dialog.id)/messages").items[-1]
    if ($recovered.modelCalls.Count -ne 2 -or !$recoveredMessage.retrieval_question.Contains('Раздел «Вложенные стены»') -or
            !$recoveredMessage.content.Contains('стр. 262 PDF') -or $recoveredMessage.content.Contains('Непроверенный ответ')) { throw 'Malformed rewrite escaped citation verification.' }
    if (($messages | ConvertTo-Json -Depth 25 -Compress) -ne ($restored | ConvertTo-Json -Depth 25 -Compress)) { throw 'Process restart changed saved messages/tool results.' }
    $continued = Send-Chat $conversation.id 'Какой код проекта я называл и какой результат calculate был до перезапуска? Инструменты повторно не вызывай. Верни код и число.'
    if (!$continued.response.content.Contains('МАЯК-731') -or !$continued.response.content.Contains('323') -or $continued.toolRounds -ne 0) { throw 'Continuation after actual process restart failed.' }
    $benchmarkCases = @(
        foreach ($day in @(1,2,6,7,8,19,20,21)) { @{ Day = $day; Model = 'fake-local'; StatusRequests = 1 } }
        @{ Day = 22; Model = 'fake-rag' }
        @{ Day = 23; Model = 'LSA'; Provider = 'lsa' }
        @{ Day = 24; Model = 'fake-citations' }
        @{ Day = 25; Model = 'fake-dialog' }
        @{ Day = 20; Model = 'fake-status-sequential'; StatusRequests = 2 }
        @{ Day = 20; Model = 'fake-status-reversed'; StatusRequests = 1 }
    )
    foreach ($case in $benchmarkCases) {
        $day = $case.Day
        $provider = if ($case.Provider) { $case.Provider } else { 'ollama' }
        $run = Api 'runs' 'Post' @{ BenchmarkId = "day$day"; Settings = @{ ProviderId = $provider; Model = $case.Model; ContextWindowTokens = 1024 } }
        for ($attempt = 0; $attempt -lt 300; $attempt++) {
            $run = Api "runs/$($run.id)"
            if ($run.status -notin @('Queued','Running')) { break }
            Start-Sleep -Milliseconds 100
        }
        $report = Api "runs/$($run.id)/artifacts/report.json"
        if ($day -eq 25) {
            if ($report.dialogues.Count -ne 2 -or $run.completedCalls -gt 28 -or $run.completedCalls -lt 14) { throw 'Incomplete dialogue benchmark.' }
            foreach ($d in $report.dialogues) {
                if ($d.history.Count -ne 15 -or $d.steps.Count -ne 7 -or @($d.steps | Where-Object { $_.probe.followup }).Count -ne 5 -or
                        @($d.steps | Where-Object { !$_.taskRetained }).Count -gt 0) { throw 'Dialogue history or task memory differs.' }
            }
            $step = $report.dialogues[0].steps[1]
            if (!$step.factConfirmed -or $step.restoredRank -ne 1 -or $step.turn.answer.proposed[0].firstPage -ne 262) { throw 'Nested-wall follow-up did not recover its evidence.' }
        }
        if ($day -eq 24 -and ($report.rows.Count -ne 15 -or $report.trapsUnknown -ne 5 -or $report.withSourcesAndQuotes -ne 1 -or
                $report.missingQuotes -ne 0 -or $report.withAllFacts -ne 0 -or $report.rows[3].reply.proposed[0].firstPage -ne 262 -or
                $run.completedCalls -ne @($report.rows | Where-Object Call).Count)) { throw 'Incomplete citation benchmark or incorrect grading.' }
        if ($day -eq 23 -and ($run.completedCalls -ne 0 -or $report.rows.Count -ne 10 -or
                $report.totals.Count -ne 12 -or $report.rows[3].results.Count -ne 12)) { throw 'Incomplete two-index comparison.' }
        if ($day -eq 22) {
            if ($run.completedCalls -ne 30 -or $report.rows.Count -ne 10 -or $report.baselineCorrect -ne 5 -or $report.ragCorrect -ne 5) { throw 'Incomplete paired RAG protocol.' }
            $requests = @(Get-Content (Join-Path $checkRoot "runs/$($run.id)/artifacts/api-requests.jsonl") | ForEach-Object { ($_ | ConvertFrom-Json).request })
            for ($n = 0; $n -lt 10; $n++) {
                $row = $report.rows[$n]
                $plain = $requests[3*$n].Messages
                $rag = $requests[3*$n+1].Messages
                $references = @($row.hits | Where-Object { $rag[1].content.Contains($_.text) })
                $expectedRank = $row.hits | Where-Object { $row.probe.goldIds -contains $_.id } | Select-Object -First 1
                if ($plain.Count -ne 2 -or $rag.Count -ne 2 -or $plain[1].content -ne $row.probe.question -or
                    $plain[0].content -ne $rag[0].content -or $references.Count -ne 3 -or
                    $rag[1].content.Contains($row.probe.expected) -or [bool]$expectedRank -ne [bool]$row.goldRank -or
                    $row.ragGrade.correct -ne ($n % 2 -eq 1)) { throw "Invalid prompt, rank, or blinded score for question $n." }
            }
        }
        if ($day -eq 21 -and ($run.completedCalls -ne 0 -or $report.Pages -lt 30 -or
                ($report.Strategies.Strategy -join ',') -ne 'fixed,structure')) { throw 'Incomplete local PDF indexes.' }
        $observations = if ($day -in @(19,20)) { @($report.Stages | ForEach-Object Checks) } else { @($report.Observations) }
        if ($day -eq 19 -and (($report.Stages.Id -join ',') -ne 'success,empty-source,source-error,summary-error,save-error' -or
            $run.completedCalls -ne 10 -or $observations.Count -eq 0)) { throw "day19 did not exercise all five MCP cases with ten model requests." }
        if ($day -eq 20) {
            $statusStage = $report.Stages | Where-Object Id -eq 'same-name'
            if (($report.Stages.Id -join ',') -ne 'full,same-name,export-offline,history-offline,cancel' -or
                $run.completedCalls -ne (7 + $case.StatusRequests) -or $observations.Count -eq 0 -or
                @($statusStage.CallNumbers).Count -ne $case.StatusRequests) {
                throw "day20 did not exercise all five orchestration cases with $($case.Model)."
            }
            $statusSteps = @($statusStage.Steps)
            $statusServers = @($statusSteps | ForEach-Object { $_.McpResult.StructuredContent.ServerId })
            $proposalCounts = @($statusStage.Outcome.ModelCalls | ForEach-Object { @($_.ToolCalls).Count }) -join ','
            $expectedProposalCounts = if ($case.StatusRequests -eq 1) { '2' } else { '1,1' }
            if (($statusSteps.PublishedName -join ',') -ne 'history__get_status,summary__get_status' -or
                ($statusSteps.Status -join ',') -ne 'Succeeded,Succeeded' -or
                ($statusServers -join ',') -ne 'history,summary' -or $proposalCounts -ne $expectedProposalCounts) {
                throw "day20 did not route both status calls to their own servers with $($case.Model)."
            }
        }
        if ($run.status -ne 'Completed' -or !$report.Completed) { throw "day$day did not finish: $($run.error)" }
        if ($day -notin @(2,21,22,23,24,25) -and @($observations | Where-Object { !$_.Passed }).Count -gt 0) { throw "day$day checks failed." }
        $material = Api "runs/$($run.id)/artifacts/experiment-materials.json"
        if (!$material.Assignment.Contains("День $day.") -or !$material.Assignment.Contains('Результат:')) { throw 'Saved assignment is incomplete.' }
        $page = Invoke-WebRequest "$baseUrl/runs/$($run.id)"
        if ($page.StatusCode -ne 200) { throw 'Run page failed.' }
        Write-Output "OK: day$day, RunId=$($run.id), calls=$($run.completedCalls), checks=$(@($observations | Where-Object Passed).Count)/$($observations.Count)"
    }
    Write-Output "OK: day1–day30 API/HTML order and previews; isolated dialogue memory and citations after restart; fourteen queue runs."
    Write-Output "Artifacts: $checkRoot"
    if ($HoldForBrowser) {
        Write-Output "Browser: $baseUrl/experiments ; $baseUrl/runs/$($run.id)"
        Write-Output "Stop file: $(Join-Path $checkRoot 'stop-server')"
        while (!(Test-Path -LiteralPath (Join-Path $checkRoot 'stop-server'))) { Start-Sleep -Milliseconds 500 }
    }
}
finally {
    for ($index = 0; $index -lt $children.Count; $index++) {
        $child = $children[$index]
        if (!$child.Process.HasExited) { $child.Process.Kill($true); $child.Process.WaitForExit() }
        [IO.File]::WriteAllText((Join-Path $checkRoot "server-$index.log"), $child.Out.GetAwaiter().GetResult() + $child.Err.GetAwaiter().GetResult())
        $child.Process.Dispose()
    }
}
