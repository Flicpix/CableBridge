param([int]$Port = 38271)
# Smoke test for the CableBridge PC bridge: SOCKS5 CONNECT via curl and UDP-in-TCP (CMD=5) DNS queries.
[Console]::OutputEncoding = [Text.Encoding]::UTF8
$ErrorActionPreference = 'Continue'
$script:fail = 0

function Test-Tcp([string]$name, [string]$url, [string]$extra = @(), [string]$ok = '^200 ') {
    $args2 = @('-sS', '-m', '30', '-x', "socks5h://127.0.0.1:$Port", '-o', 'NUL', '-w', '%{http_code} %{size_download} bytes %{time_total}s') + $extra + @($url)
    $errFile = [IO.Path]::GetTempFileName()
    $out = (& curl.exe @args2 2>$errFile | Out-String).Trim()
    $err = (Get-Content $errFile -ErrorAction SilentlyContinue | Out-String).Trim()
    Remove-Item $errFile -Force -ErrorAction SilentlyContinue
    $code = $LASTEXITCODE
    if ($code -eq 0 -and $out -match $ok) {
        Write-Host "[OK]   TCP CONNECT $name -> HTTP $out"
    } else {
        Write-Host "[FAIL] TCP CONNECT $name -> exit=$code out='$out' err='$err'"
        $script:fail++
    }
}

function Read-Exact($ns, [int]$count) {
    $buf = New-Object byte[] $count
    $got = 0
    while ($got -lt $count) {
        $k = $ns.Read($buf, $got, $count - $got)
        if ($k -le 0) { throw 'unexpected EOF' }
        $got += $k
    }
    return ,$buf
}

function Test-UdpDns([string]$hostName, [int]$id, $udp, $ns) {
    $payload = New-Object System.Collections.Generic.List[byte]
    $payload.AddRange([byte[]]@((($id -shr 8) -band 0xFF), ($id -band 0xFF), 0x01, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00))
    foreach ($label in $hostName.Split('.')) {
        $payload.Add([byte]$label.Length)
        $payload.AddRange([System.Text.Encoding]::ASCII.GetBytes($label))
    }
    $payload.AddRange([byte[]]@(0, 0, 1, 0, 1))
    $data = $payload.ToArray()

    $frame = New-Object System.Collections.Generic.List[byte]
    $frame.AddRange([byte[]]@([byte](($data.Length -shr 8) -band 0xFF), [byte]($data.Length -band 0xFF), 10, 1, 1, 1, 1, 1, 0, 53))
    $frame.AddRange($data)
    $arr = $frame.ToArray()
    $ns.Write($arr, 0, $arr.Length)
    $ns.Flush()

    $prefix = Read-Exact $ns 3
    $dl = ([int]$prefix[0] -shl 8) -bor [int]$prefix[1]
    $hl = $prefix[2]
    $alen = $hl - 3
    $rest = Read-Exact $ns ($alen + $dl)
    $atyp = $rest[0]
    $port = ([int]$rest[$alen - 2] -shl 8) -bor [int]$rest[$alen - 1]
    $dns = $rest[$alen..($rest.Length - 1)]
    $rcode = $dns[3] -band 0x0F
    $answers = ([int]$dns[6] -shl 8) -bor [int]$dns[7]
    $rid = ([int]$dns[0] -shl 8) -bor [int]$dns[1]
    $ok = ($rcode -eq 0) -and ($answers -ge 1) -and ($rid -eq $id) -and ($port -eq 53) -and ($atyp -eq 1)
    if ($ok) {
        Write-Host "[OK]   UDP-in-TCP DNS $hostName -> $dl bytes from 1.1.1.1:53, rcode=$rcode, answers=$answers"
    } else {
        Write-Host "[FAIL] UDP-in-TCP DNS $hostName -> atyp=$atyp port=$port rcode=$rcode answers=$answers id=$rid"
        $script:fail++
    }
}

Write-Host "CableBridge bridge test on 127.0.0.1:$Port"
Test-Tcp 'api.ipify.org (HTTPS)' 'https://api.ipify.org'
Test-Tcp 'cloudflare 2MB (HTTPS)' 'https://speed.cloudflare.com/__down?bytes=2000000'
Test-Tcp 'http://example.com' 'http://example.com/'
$exIp = ([System.Net.Dns]::GetHostAddresses('example.com') | Where-Object { $_.AddressFamily -eq 'InterNetwork' } | Select-Object -First 1).IPAddressToString
Test-Tcp "literal IPv4 ($exIp)" "http://$exIp/" @('-H', 'Host: example.com') '^[234]'

$client = New-Object System.Net.Sockets.TcpClient
try {
    $client.Connect('127.0.0.1', $Port)
    $ns = $client.GetStream()
    $ns.ReadTimeout = 10000
    $ns.WriteTimeout = 10000
    $ns.Write([byte[]]@(5, 1, 0), 0, 3)
    $greet = Read-Exact $ns 2
    if ($greet[0] -ne 5 -or $greet[1] -ne 0) { throw "bad greeting: $($greet -join ',')" }
    # CMD=5 (FWD_UDP) to 0.0.0.0:0
    $ns.Write([byte[]]@(5, 5, 0, 1, 0, 0, 0, 0, 0, 0), 0, 10)
    $rep = Read-Exact $ns 10
    if ($rep[0] -ne 5 -or $rep[1] -ne 0) { throw "CMD=5 rejected: code $($rep[1])" }
    Test-UdpDns 'example.com' 0x1234 $null $ns
    Test-UdpDns 'ya.ru' 0x5678 $null $ns
    Test-UdpDns 'cdn.jsdelivr.net' 0x9ABC $null $ns
} catch {
    Write-Host "[FAIL] UDP-in-TCP session: $($_.Exception.Message)"
    $script:fail++
} finally {
    $client.Close()
}

if ($script:fail -eq 0) { Write-Host 'ALL TESTS PASSED'; exit 0 } else { Write-Host "$($script:fail) TEST(S) FAILED"; exit 1 }
