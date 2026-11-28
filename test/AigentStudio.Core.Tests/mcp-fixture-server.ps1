# A minimal stdio MCP server for the MCP tests: newline-delimited JSON-RPC on stdin and stdout.
# Tools are listed on two pages. "echo" returns its value; "environment" reports what the server process can see.

function Send-Message($message) {
    [Console]::Out.WriteLine(($message | ConvertTo-Json -Compress -Depth 10))
    [Console]::Out.Flush()
}

while ($null -ne ($line = [Console]::In.ReadLine())) {
    $message = $line | ConvertFrom-Json

    # Notifications have no ID and need no answer.
    if ($null -eq $message.id) { continue }

    # Answer the requests the client sends.
    switch ($message.method) {
        'initialize' {
            Send-Message @{ jsonrpc = '2.0'; id = $message.id; result = @{
                protocolVersion = $message.params.protocolVersion; capabilities = @{ tools = @{} }; serverInfo = @{ name = 'fixture'; version = '1' } } }
        }
        'tools/list' {
            $schema = @{ type = 'object'; properties = @{ value = @{ type = 'string' } } }
            if ($null -eq $message.params.cursor) {
                Send-Message @{ jsonrpc = '2.0'; id = $message.id; result = @{ tools = @(@{ name = 'echo'; description = 'Echoes a value.'; inputSchema = $schema }); nextCursor = 'page2' } }
            } else {
                Send-Message @{ jsonrpc = '2.0'; id = $message.id; result = @{ tools = @(@{ name = 'environment'; inputSchema = @{ type = 'object' } }) } }
            }
        }
        'tools/call' {
            if ($message.params.name -eq 'echo') { $text = $message.params.arguments.value }
            else { $text = "$($env:TEST_MCP_SECRET):$($env:TEST_MCP_ENV):$($env:AIGENT_TEST_HIDDEN):$((Get-Location).Path)" }
            Send-Message @{ jsonrpc = '2.0'; id = $message.id; result = @{ content = @(@{ type = 'text'; text = $text }); isError = $false } }
        }
        default {
            Send-Message @{ jsonrpc = '2.0'; id = $message.id; error = @{ code = -32601; message = 'Method not found' } }
        }
    }
}
