#Requires -Version 7.4
# The parts are independent and can run at the same time (with -NoBuild).
# Runs the Loot Service with a real Inventory Service, worker, PostgreSQL and Redis, all disposable.
param([string]$PostgresImage = 'postgres:14.2-alpine3.15', [int]$RandomSteps = 250, [int]$Seed = (Get-Random),
    [ValidateSet('All', 'Rules', 'Random')][string]$Part = 'All', [switch]$NoBuild)

$ErrorActionPreference = 'Stop'
$src = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
$testId = 'loot-it-' + [guid]::NewGuid().ToString('N').Substring(0, 12)
$pg = "$testId-pg"
$redis = "$testId-redis"
$logDir = New-Item -ItemType Directory -Path (Join-Path ([IO.Path]::GetTempPath()) $testId)
$tenant = 'eeeeeeee-0000-0000-0000-000000000001'
$mara, $odo, $pim, $stranger = 101, 102, 103, 104
$password = [guid]::NewGuid().ToString('N')
$token = [guid]::NewGuid().ToString('N')
$gameToken = [guid]::NewGuid().ToString('N')
$processes = [System.Collections.Generic.List[System.Diagnostics.Process]]::new()
$containers = [System.Collections.Generic.List[string]]::new()
$script:assertions = 0

function Assert($value, [string]$message) { if (-not $value) { throw "$message (last inventory refusal: $script:refusal)" }; $script:assertions++ }
function Docker-Call { $output = & docker @args; if ($LASTEXITCODE -ne 0) { throw "Docker command failed with exit $LASTEXITCODE." }; $output }
function Sql([string]$query) {
    $output = $query | & docker exec -i $pg psql -XqAt -v ON_ERROR_STOP=1 -U postgres -d openworldserver
    if ($LASTEXITCODE -ne 0) { throw "Fixture SQL failed with exit $LASTEXITCODE." }
    $output
}
function Wait-For([scriptblock]$condition, [string]$message) {
    for ($attempt = 0; $attempt -lt 120; $attempt++) { if (& $condition) { return }; Start-Sleep -Milliseconds 125 }
    throw $message
}
function Free-Port {
    $listener = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0); $listener.Start()
    $port = $listener.LocalEndpoint.Port; $listener.Stop(); $port
}
function Start-Service([string]$project, [string]$name, [int]$port, [hashtable]$settings) {
    $process = @{
        FilePath = 'dotnet'; ArgumentList = '"' + (Join-Path $src "$project/bin/Release/net10.0/$project.dll") + '"'; PassThru = $true
        Environment = @{ ASPNETCORE_URLS = "http://127.0.0.1:$port"; Logging__LogLevel__Default = 'Warning' } + $settings
        RedirectStandardOutput = (Join-Path $logDir "$name.out"); RedirectStandardError = (Join-Path $logDir "$name.err")
    }
    if ($IsWindows) { $process.WindowStyle = 'Hidden' }
    $processes.Add((Start-Process @process))
}
function Request([string]$method, [string]$uri, $body, [string]$bearer = $token) {
    $request = @{ Uri = $uri; Method = $method; Headers = @{ Authorization = "Bearer $bearer" }; SkipHttpErrorCheck = $true; TimeoutSec = 10 }
    if ($null -ne $body) { $request.Body = $body | ConvertTo-Json -Depth 12 -Compress; $request.ContentType = 'application/json' }
    $response = Invoke-WebRequest @request
    @{ Status = [int]$response.StatusCode; Json = $(if ($response.Content) { $response.Content | ConvertFrom-Json }) }
}
function Loot([string]$method, [string]$path, $body = @{}, [string]$bearer = $gameToken) { Request $method "$lootUrl$path" $body $bearer }
function Must($response, [string]$what) {
    if ($response.Status -ne 200) { throw "$what failed with $($response.Status) $($response.Json | ConvertTo-Json -Compress)" }
    $script:assertions++
    $response.Json
}
# One inventory command, until it is committed. 409 is an answer too: it returns $null then.
function Inventory([int]$character, [string]$operation, [hashtable]$fields) {
    $command = @{ commandId = [guid]::NewGuid().ToString(); operation = $operation; issuedAt = [datetimeoffset]::UtcNow.ToString('o') } + $fields
    if ($operation -ne 'setAuthority') { $command.authorityGeneration = $generation }
    for ($attempt = 0; $attempt -lt 100; $attempt++) {
        $response = Request Post "$inventoryUrl/characters/$character/inventory/commands" $command
        if ($response.Status -eq 200) { return $response.Json }
        if ($response.Status -eq 409) { $script:refusal = $response.Json.code; return $null }
        if ($response.Status -notin 202, 503) { throw "$operation failed with $($response.Status) $($response.Json | ConvertTo-Json -Compress)" }
        Start-Sleep -Milliseconds 20
    }
    throw "$operation did not commit."
}
function Stage([int]$character, $items) {
    if (@($items).Count -eq 0) { return }
    $rewards = @(foreach ($item in $items) {
        $reward = @{ rewardId = $item.rewardId; definitionId = $item.definitionId; quantity = $item.quantity }
        if ($null -ne $item.condition) { $reward.condition = $item.condition }
        $reward
    })
    $null = Inventory $character stageLoot @{ rewards = $rewards }
}
function Take([int]$character, $item, [string]$bag = 'bag') {
    $record = (Request Get "$inventoryUrl/characters/$character/inventory/loot/$($item.rewardId)").Json
    Inventory $character claimLoot @{ rewardId = $item.rewardId; itemInstanceId = $record.itemInstanceId; containerId = $bag }
}
function Return-Items([int]$character, $items) {
    if (@($items).Count -gt 0) { $null = Inventory $character returnLoot @{ rewardIds = @($items | ForEach-Object rewardId) } }
}
function Open([int]$character, [string]$key, $party = $null, [string]$table = 'chest', [string]$openId = [guid]::NewGuid().ToString()) {
    $body = @{ openId = $openId; sourceKey = "$run/$key"; tableId = $table; characterId = $character; context = @{ depth = -1 } }
    if ($party) { $body.party = $party }
    Loot Post '/sessions' $body
}
function Close([int]$character, $session) {
    Return-Items $character $session.items
    Must (Loot Post "/sessions/$($session.sessionId)/close") 'Close'
}
function Held([int]$character, $giveUp = @()) { @((Must (Loot Post "/characters/$character/held" @{ giveUp = @($giveUp) }) 'Held').items) }
function Report($inside) { Loot Put "/runs/$run" @{ server = '1/T5'; inside = @($inside) } }
function Party([string]$default, [hashtable]$categories = @{}, $present = @($mara, $odo, $pim), [string]$id = $partyId) {
    @{ id = $id; contractRevision = 1; present = @($present); rules = @{ default = $default; leader = $mara; categories = $categories } }
}
function Marks($session) { @($session.items | ForEach-Object mark | Sort-Object -Unique) -join ',' }

try {
    if (-not $NoBuild) {
        foreach ($project in 'OWSInventoryService', 'OWSLootService') {
            & dotnet build (Join-Path $src "$project/$project.csproj") -c Release --nologo -v q
            if ($LASTEXITCODE -ne 0) { throw "$project build failed." }
        }
    }
    $mounts = foreach ($file in 'setup.sql', 'z-inventory.sql', 'z-loot.sql') { '-v'; "$src/.docker/postgres/$($file):/docker-entrypoint-initdb.d/$($file):ro" }
    Docker-Call run -d --rm --name $pg -e "POSTGRES_PASSWORD=$password" -p 127.0.0.1::5432 @mounts $PostgresImage | Out-Null
    $containers.Add($pg)
    Docker-Call run -d --rm --name $redis -p 127.0.0.1::6379 redis:7-alpine redis-server --maxmemory-policy noeviction | Out-Null
    $containers.Add($redis)
    $pgPort = (Docker-Call port $pg 5432/tcp).Split(':')[-1]
    $redisPort = (Docker-Call port $redis 6379/tcp).Split(':')[-1]
    Wait-For {
        (& docker exec -e "PGPASSWORD=$password" $pg psql -h 127.0.0.1 -U postgres -d openworldserver -Atc "SELECT to_regproc('ows_loot.release_character') IS NOT NULL" 2>$null) -eq 't'
    } 'PostgreSQL clean initialization did not finish.'
    Get-Content -Raw "$src/.docker/postgres/z-loot.sql" | & docker exec -i $pg psql -Xq -v ON_ERROR_STOP=1 -U postgres 2>$null
    Assert ($LASTEXITCODE -eq 0) 'The schema could not be applied twice.'
    Sql "INSERT INTO customers (customerguid, customername, customeremail) VALUES ('$tenant', 'Loot', 'loot@example.test');"
    foreach ($character in $mara, $odo, $pim, $stranger) {
        Sql "INSERT INTO characters (customerguid, characterid, email, charname, x, y, z, perception, acrobatics, climb, stealth, classid) VALUES ('$tenant', $character, 'c$character@example.test', 'C$character', 0, 0, 0, 0, 0, 0, 0, 0);"
    }
    $connection = "Host=127.0.0.1;Port=$pgPort;Database=openworldserver;Username=postgres;Password=$password;Timeout=3;Command Timeout=5"
    $digest = { param($text) [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($text))) }
    $inventorySettings = @{
        ConnectionStrings__InventoryPostgres = $connection; ConnectionStrings__InventoryRedis = "127.0.0.1:$redisPort,abortConnect=false"
        Inventory__Credentials__0__Name = 'game'; Inventory__Credentials__0__CustomerGuid = $tenant
        Inventory__Credentials__0__Manage = 'true'; Inventory__Credentials__0__Sha256 = (& $digest $token)
    }
    $inventoryPort, $lootPort = (Free-Port), (Free-Port)
    Start-Service OWSInventoryService api $inventoryPort $inventorySettings
    Start-Service OWSInventoryService worker (Free-Port) ($inventorySettings + @{ Inventory__RunWorker = 'true' })
    Start-Service OWSLootService loot $lootPort @{
        ConnectionStrings__LootPostgres = $connection; Loot__PartyWaitSeconds = '2'
        Loot__Credentials__0__Name = 'publisher'; Loot__Credentials__0__CustomerGuid = $tenant
        Loot__Credentials__0__Manage = 'true'; Loot__Credentials__0__Sha256 = (& $digest $token)
        Loot__Credentials__1__Name = 'game'; Loot__Credentials__1__CustomerGuid = $tenant; Loot__Credentials__1__Sha256 = (& $digest $gameToken)
    }
    $inventoryUrl, $lootUrl = "http://127.0.0.1:$inventoryPort/v1", "http://127.0.0.1:$lootPort/v1"
    foreach ($port in $inventoryPort, $lootPort) {
        Wait-For { try { (Invoke-WebRequest "http://127.0.0.1:$port/health/ready" -TimeoutSec 2 -SkipHttpErrorCheck).StatusCode -eq 200 } catch { $false } } 'A service did not start.'
    }
    foreach ($item in @(@('coin', 50), @('bread', 20), @('sword', 1), @('gem', 1))) {
        $null = Must (Request Put "$inventoryUrl/definitions/$($item[0])" @{ definitionId = $item[0]; name = $item[0]; maxStack = $item[1] }) 'Definition'
    }
    $null = Must (Request Put "$inventoryUrl/container-templates/bag" @{ containerId = 'bag'; slotted = $false }) 'Template'
    $null = Must (Request Put "$inventoryUrl/container-templates/purse" @{ containerId = 'purse'; slotted = $false; capacity = 1 }) 'Template'
    $generation = [guid]::NewGuid().ToString()
    foreach ($character in $mara, $odo, $pim, $stranger) { $null = Inventory $character setAuthority @{ newAuthority = 'game'; newAuthorityGeneration = $generation } }

    # ---- Publishing and rolling
    $chest = @{ tableId = 'chest'; pools = @(
        @{ name = 'coin'; rolls = @(1, 1); entries = @(@{ item = 'coin'; quantity = @(60, 60); weight = 1 }) }
        @{ name = 'food'; rolls = @(2, 2); entries = @(@{ item = 'bread'; quantity = @(1, 3); weight = 1 }) }
        @{ name = 'arms'; rolls = @(1, 1); entries = @(@{ item = 'sword'; weight = 1; condition = @(40, 60) }) }) }
    $rare = @{ tableId = 'rare'; pools = @(@{ name = 'gem'; rolls = @(1, 1); entries = @(
        @{ item = 'gem'; weight = 1 }, @{ table = 'food'; weight = 3; minDepth = 0 }, @{ nothing = $true; weight = 4 }) }) }
    $food = @{ tableId = 'food'; pools = @(@{ name = 'food'; rolls = @(1, 2); entries = @(@{ item = 'bread'; quantity = @(2, 4); weight = 1 }) }) }
    $nothing = @{ tableId = 'nothing'; pools = @(@{ name = 'dust'; rolls = @(1, 1); entries = @(@{ nothing = $true; weight = 1 }) }) }
    $catalog = @{ tables = @($chest, $rare, $food, $nothing); categories = @{ sword = 'weapons'; coin = 'coin' } }
    Assert ((Loot Put '/catalog' $catalog).Status -eq 403) 'A game credential could publish tables.'
    Assert ((Loot Put '/catalog' $catalog 'x'.PadRight(40, 'x')).Status -eq 401) 'An unknown token was accepted.'
    Assert ((Must (Loot Put '/catalog' $catalog $token) 'Publish').versions.chest -eq 1) 'The first version was not 1.'
    Assert ((Must (Loot Put '/catalog' $catalog $token) 'Publish').versions.chest -eq 1) 'Publishing the same table made a new version.'
    $food.pools[0].entries[0].weight = 2
    Assert ((Must (Loot Put '/catalog' @{ tables = @($food) } $token) 'Publish').versions.food -eq 2) 'A changed table kept its version.'
    foreach ($bad in @(
        @{ tableId = 'food'; pools = @(@{ name = 'loop'; rolls = @(1, 1); entries = @(@{ table = 'rare'; weight = 1 }) }) }
        @{ tableId = 'big'; pools = @(@{ name = 'big'; rolls = @(1, 1); entries = @(@{ item = 'sword'; quantity = @(1, 33); weight = 1 }) }) }
        @{ tableId = 'typo'; pools = @(@{ name = 'typo'; rolls = @(1, 1); entries = @(@{ item = 'swrd'; weight = 1 }) }) }
        @{ tableId = 'both'; pools = @(@{ name = 'both'; rolls = @(1, 1); entries = @(@{ item = 'sword'; nothing = $true; weight = 1 }) }) }
        @{ tableId = 'field'; pools = @(@{ name = 'field'; rolls = @(1, 1); entries = @(@{ item = 'sword'; wieght = 9; weight = 1 }) }) })) {
        Assert ((Loot Put '/catalog' @{ tables = @($bad) } $token).Status -eq 400) "The invalid table $($bad.tableId) was published."
    }
    $run = [guid]::NewGuid().ToString()
    $partyId = [guid]::NewGuid().ToString()
    if ($Part -ne 'Random') {
    $typo = Loot Put '/catalog' @{ tables = @(@{ tableId = 'field'; pools = @(@{ name = 'field'; rolls = @(1, 1); entries = @(@{ wieght = 9 }) }) }) } $token
    Assert ($typo.Json.detail -like '*wieght*') 'A misspelled field was not named.'
    $rolls = 40000
    $deep = Must (Loot Post '/tables/rare/simulate' @{ rolls = $rolls; context = @{ depth = 1 } } $token) 'Simulate'
    $chance = @{}
    foreach ($entry in $deep.items) { $chance[$entry.definitionId] = $entry }
    # Five standard deviations: about one false alarm in a million runs.
    Assert ([Math]::Abs($chance.gem.chance - 0.125) -lt 5 * [Math]::Sqrt(0.125 * 0.875 / $rolls)) "A gem's chance was $($chance.gem.chance), not 0.125."
    Assert ([Math]::Abs($chance.bread.chance - 0.375) -lt 5 * [Math]::Sqrt(0.375 * 0.625 / $rolls)) "Bread's chance was $($chance.bread.chance), not 0.375."
    Assert ([Math]::Abs($chance.bread.averageQuantity - 0.375 * 1.5 * 3) -lt 0.06) "Bread averaged $($chance.bread.averageQuantity), not 1.6875."
    $shallow = Must (Loot Post '/tables/rare/simulate' @{ rolls = $rolls; context = @{ depth = -1 } } $token) 'Simulate'
    Assert ($shallow.items.Count -eq 1 -and [Math]::Abs($shallow.emptyChance - 0.8) -lt 0.011) 'An entry was rolled outside its depth.'

    # ---- One player
    Assert ((Open $mara 'c1').Status -eq 409) 'A container was opened in a run nobody reported.'
    $null = Must (Report @()) 'Report'
    Assert ((Open $mara 'c1' -table 'missing').Status -eq 404) 'An unknown table was rolled.'
    Assert ((Open 999 'c1').Status -eq 404) 'An unknown character opened a container.'
    $openId = [guid]::NewGuid().ToString()
    $first = Must (Open $mara 'c1' -openId $openId) 'Open'
    Assert ((@($first.items | Where-Object definitionId -eq coin | ForEach-Object quantity | Sort-Object) -join ',') -eq '10,50' -and $first.items.Count -eq 5) 'A large quantity was not split into stacks.'
    $again = Must (Open $mara 'c1' -openId $openId) 'Open again'
    Assert ($again.sessionId -eq $first.sessionId -and (-join $again.items.rewardId) -eq (-join $first.items.rewardId)) 'A repeated opening rolled again.'
    Assert ((Open $odo 'c1').Json.code -eq 'container_in_use') 'Two players opened one container.'
    Assert ((Open $mara 'c2').Json.code -eq 'character_has_session') 'One player opened two containers.'
    Assert ((Loot Post "/sessions/$($first.sessionId)/close").Json.code -eq 'items_without_record') 'A session was closed before its items had a record.'
    Stage $mara $first.items
    Assert ((Loot Post "/sessions/$($first.sessionId)/close").Json.code -eq 'items_in_hidden_inventory') 'A session was closed with items in the hidden inventory.'
    $sword = $first.items | Where-Object definitionId -eq sword
    $null = Take $mara $sword
    Assert ((Close $mara $first).remaining -eq 4) 'The container did not keep what was left.'
    $null = Must (Loot Post "/sessions/$($first.sessionId)/close") 'Close again'
    Assert ((Open $mara 'c1' -openId $openId).Json.code -eq 'session_closed') 'A closed session was opened again.'
    $second = Must (Open $odo 'c1') 'Second open'
    Assert ($second.items.Count -eq 4 -and 'sword' -notin $second.items.definitionId -and (Marks $second) -eq 'free') 'The second player did not find what the first one left.'
    Stage $odo $second.items
    $fifty = $second.items | Where-Object quantity -eq 50
    $ten = $second.items | Where-Object quantity -eq 10
    $null = Inventory $odo grant @{ containerId = 'purse'; definitionId = 'coin'; quantity = 45 }
    Assert ((Take $odo $fifty 'purse').items.Count -eq 2) 'A full purse did not take part of the stack.'
    Assert ((Close $odo $second).remaining -eq 4) 'A partly taken stack was lost.'
    $third = Must (Open $pim 'c1') 'Third open'
    Assert ((@($third.items | Where-Object definitionId -eq coin | ForEach-Object quantity | Sort-Object) -join ',') -eq '10,45') 'The rest of a partly taken stack did not go back.'
    $null = Close $pim $third # Returned without ever being staged.
    Assert ((Must (Open $pim 'c1') 'Fourth open').items.Count -eq 4) 'Items returned before staging were lost.'
    $null = Close $pim (Must (Loot Post "/sessions/$(Sql "SELECT session_id FROM ows_loot.sessions WHERE state = 'open'")/pass" @{ itemId = $ten.itemId }) 'Pass on a free item')
    $empty = Must (Open $pim 'dust' -table 'nothing') 'Open empty'
    Assert ($empty.items.Count -eq 0 -and (Close $pim $empty).remaining -eq 0) 'An empty container could not be opened and closed.'

    # ---- Holding
    $held = Must (Open $pim 'c3') 'Open'
    Stage $pim $held.items
    $null = Take $pim ($held.items | Where-Object definitionId -eq sword)
    Return-Items $pim @($held.items | Where-Object quantity -eq 50)
    $after = Must (Loot Post "/sessions/$($held.sessionId)/hold") 'Hold'
    Assert ($after.state -eq 'held' -and $after.remaining -eq 1) 'Holding did not put the returned item back.'
    Assert ((Must (Loot Post "/sessions/$($held.sessionId)/hold") 'Hold again').state -eq 'held') 'Holding twice failed.'
    Assert ((Open $pim 'c4').Json.code -eq 'held_items_waiting') 'A player with held items opened another container.'
    $other = Must (Open $odo 'c3') 'Open after hold'
    Assert ($other.items.Count -eq 1 -and $other.items[0].quantity -eq 50) 'A held session kept its container locked, or its items were still in it.'
    $null = Close $odo $other
    $waiting = Held $pim
    Assert ($waiting.Count -eq 3 -and @($waiting | Where-Object { -not $_.staged -or -not $_.containerExists }).Count -eq 0) 'Held items were not listed.'
    $null = Take $pim $waiting[0]
    Return-Items $pim $waiting[1..2]
    Assert ((Held $pim @($waiting[1..2].rewardId)).Count -eq 0) 'Items a player gave up were still held.'
    Assert ((Must (Open $odo 'c3') 'Open').items.Count -eq 3) 'Items a player gave up did not go back.'
    $null = Close $odo (Must (Loot Post "/sessions/$(Sql "SELECT session_id FROM ows_loot.sessions WHERE state = 'open'")/pass" @{ itemId = $ten.itemId }) 'View')

    # ---- Contracts
    Assert ((Open $mara 'p0' (Party lots @{} @($odo, $pim))).Status -eq 400) 'An absent player opened a container for the party.'
    $byCategory = Must (Open $odo 'p1' (Party leader @{ weapons = $pim; coin = $stranger })) 'Open for a party'
    $marks = @{}
    foreach ($item in $byCategory.items) { $marks[$item.definitionId] = $item.mark }
    Assert ($byCategory.items.Count -eq 5 -and (Marks $byCategory) -eq 'claimed') 'The opener was not shown every item as claimed.'
    Assert (($byCategory.reservations | Where-Object characterId -eq $pim).count -eq 1 -and ($byCategory.reservations | Where-Object characterId -eq $mara).count -eq 4) 'A category rule or its fallback to the leader was wrong.'
    Stage $odo $byCategory.items
    Assert ((Loot Post "/sessions/$($byCategory.sessionId)/hold").Json.code -eq 'claimed_items_in_hidden_inventory') 'Claimed items were held for the opener.'
    $null = Close $odo $byCategory
    $lead = Must (Open $mara 'p1' (Party leader)) 'Leader opens'
    Assert ((Marks $lead) -eq 'claimed,yours' -and $lead.reservations.Count -eq 0) 'The leader was not offered what the contract gave them.'
    Stage $mara $lead.items
    $bread = @($lead.items | Where-Object definitionId -eq bread)
    $gift = Must (Loot Post "/sessions/$($lead.sessionId)/give" @{ itemId = $bread[0].itemId; characterId = $odo }) 'Give'
    Assert (($gift.items | Where-Object itemId -eq $bread[0].itemId).mark -eq 'claimed') 'A gift was still offered to the leader.'
    $null = Must (Loot Post "/sessions/$($lead.sessionId)/give" @{ itemId = $bread[0].itemId; characterId = $odo }) 'Give again'
    Assert ((Loot Post "/sessions/$($lead.sessionId)/give" @{ itemId = $bread[0].itemId; characterId = $pim }).Status -eq 403) 'A gift was given twice.'
    Assert ((Loot Post "/sessions/$($lead.sessionId)/give" @{ itemId = $bread[1].itemId; characterId = $stranger }).Status -eq 403) 'A stranger was given an item.'
    $coins = $lead.items | Where-Object quantity -eq 10
    $null = Take $mara $coins
    Assert ((Loot Post "/sessions/$($lead.sessionId)/give" @{ itemId = $coins.itemId; characterId = $odo }).Json.code -eq 'item_taken') 'A taken item was given away.'
    $null = Must (Loot Post "/sessions/$($lead.sessionId)/pass" @{ itemId = $bread[1].itemId }) 'Pass'
    $null = Close $mara $lead
    $outside = Must (Open $stranger 'p1') 'Stranger opens'
    Assert ($outside.items.Count -eq 4 -and @($outside.items | Where-Object mark -eq free).itemId -eq $bread[1].itemId) 'A stranger was offered more than the passed item.'
    $null = Close $stranger $outside
    $mine = Must (Open $odo 'p1' (Party leader)) 'Member opens'
    Assert (@($mine.items | Where-Object mark -eq yours).itemId -eq $bread[0].itemId) 'A gift did not wait for its member.'
    $null = Close $odo $mine
    Start-Sleep -Milliseconds 2100
    $outside = Must (Open $stranger 'p1') 'Stranger opens later'
    Assert (@($outside.items | Where-Object mark -eq claimed).Count -eq 3) 'The wait opened reservations to strangers.'
    $null = Close $stranger $outside
    $late = Must (Open $odo 'p1' (Party leader)) 'Member opens later'
    Assert ('claimed' -notin $late.items.mark -and @($late.items | Where-Object mark -eq yours).Count -eq 1) 'The wait did not open reservations to the party, or closing ended one.'
    $null = Close $odo $late
    $wins = @{ $mara = 0; $odo = 0; $pim = 0 }
    foreach ($n in 1..24) {
        $lots = Must (Open $mara "lots$n" (Party lots)) 'Open for lots'
        foreach ($entry in $lots.reservations) { $wins[[int]$entry.characterId] += $entry.count }
        $null = Close $mara $lots
    }
    # 120 items, 40 each on average. 15 is almost five standard deviations away.
    Assert (($wins.Values | Measure-Object -Sum).Sum -eq 120 -and ($wins.Values | Measure-Object -Minimum).Minimum -gt 15) "Lots were not cast evenly: $($wins.Values -join ', ')."

    # ---- Lost containers
    $body = Must (Open $mara 'body1') 'Search a body'
    Assert ((Loot Post '/containers/expire' @{ sourceKey = "$run/body1" }).Status -eq 409) 'A body expired while it was searched.'
    $null = Close $mara $body
    $null = Must (Loot Post '/containers/expire' @{ sourceKey = "$run/body1" }) 'Expire'
    $null = Must (Loot Post '/containers/expire' @{ sourceKey = "$run/body2" }) 'Expire an unopened body'
    Assert ((Open $mara 'body1').Status -eq 410) 'An expired body was opened.'
    Sql "UPDATE ows_loot.container_items SET quantity = 0"
    $crash = Must (Open $odo 'crash' (Party leader @{ weapons = $pim; coin = $odo })) 'Open before a crash'
    Stage $odo $crash.items
    $null = Must (Report @($odo, $pim)) 'Report' # The leader has left the dungeon.
    $oldRun = $run
    $run = [guid]::NewGuid().ToString()
    $left = @((Must (Report @()) 'First report of the next run').openSessions)
    Assert ($left.Count -eq 1 -and $left[0].characterId -eq $odo -and $left[0].items.Count -eq 5) 'The next run did not get the sessions the last one left open.'
    Assert ((Loot Put "/runs/$oldRun" @{ server = '1/T5' }).Json.code -eq 'run_ended') 'An ended run was reported again.'
    Return-Items $odo @($left[0].items | Where-Object mark -eq claimed)
    $null = Must (Loot Post "/sessions/$($left[0].sessionId)/hold") 'Hold after the crash'
    Assert (@((Must (Report @()) 'Second report').openSessions).Count -eq 0) 'Settled sessions were listed again.'
    $pimHeld, $odoHeld = (Held $pim), (Held $odo)
    Assert ($pimHeld.Count -eq 1 -and $odoHeld.Count -eq 4) 'Items of an absent leader were not offered to the party.'
    Assert ('sword' -in $pimHeld.definitionId -and @($odoHeld | Where-Object definitionId -eq coin).Count -eq 2 -and (Held $mara).Count -eq 0) 'Recovered items went to the wrong members.'
    $null = Must (Report @()) 'Third report'
    Assert ((Held $pim).Count -eq $pimHeld.Count) 'Items were recovered twice.'
    foreach ($character in $pim, $odo) {
        $list = Held $character
        Stage $character @($list | Where-Object { -not $_.staged })
        Return-Items $character $list[0]
        Assert ((Held $character).Count -eq $list.Count) 'An item on its way back to a lost container was lost.'
        $list = Held $character
        Stage $character @($list | Where-Object { -not $_.staged })
        foreach ($item in $list[1..($list.Count - 1)]) { $null = Take $character $item }
        Return-Items $character $list[0]
        Assert ((Held $character @($list[0].rewardId)).Count -eq 0) 'An item given up after its container was lost came back.'
    }

    # ---- Warnings and clean-up
    $warnings = { param($id) @(Get-ChildItem -LiteralPath $logDir | Select-String -SimpleMatch "Loot session $id").Count }
    $stuck = Must (Open $mara 'stuck') 'Open one that gets stuck'
    Stage $mara $stuck.items
    $null = Must (Report @($mara)) 'Report'
    Start-Sleep -Milliseconds 300
    Assert ((& $warnings $stuck.sessionId) -eq 0) 'A new session was reported as stuck.'
    Sql "UPDATE ows_loot.sessions SET opened_at = now() - interval '10 minutes' WHERE session_id = '$($stuck.sessionId)'"
    1..3 | ForEach-Object { $null = Must (Report @($mara)) 'Report' }
    Wait-For { (& $warnings $stuck.sessionId) -gt 0 } 'A stuck session was not reported.'
    Start-Sleep -Milliseconds 300
    Assert ((& $warnings $stuck.sessionId) -eq 1) 'A stuck session was reported more than once.'
    $null = Close $mara $stuck

    $exists = { param($id) (Sql "SELECT count(*) FROM ows_loot.runs WHERE run_id = '$id'") -eq '1' }
    $null = Must (Report @()) 'Report'
    Assert (& $exists $oldRun) 'A run was deleted too early.'
    Sql "UPDATE ows_loot.runs SET started_at = started_at - interval '31 days', ended_at = ended_at - interval '31 days', recovered_at = recovered_at - interval '31 days' WHERE run_id = '$oldRun'"
    $waiting = Sql "UPDATE ows_loot.sessions SET state = 'held' WHERE session_id = (SELECT s.session_id FROM ows_loot.sessions s JOIN ows_loot.containers c USING (container_id) WHERE c.run_id = '$oldRun' AND s.state = 'closed' LIMIT 1) RETURNING session_id"
    Assert ($waiting -and (Sql "SELECT count(*) FROM ows_loot.sessions s JOIN ows_loot.containers c USING (container_id) WHERE c.run_id = '$oldRun' AND s.state = 'open'") -eq '0') 'The old run has no session to wait for.'
    $null = Must (Report @()) 'Report'
    Assert (& $exists $oldRun) 'A run was deleted while loot from it waits for someone.'
    Sql "UPDATE ows_loot.sessions SET state = 'closed' WHERE session_id = '$waiting'"
    $null = Must (Report @()) 'Report'
    Assert (-not (& $exists $oldRun) -and (& $exists $run)) 'An old run was not deleted, or the current one was.'
    Assert ((Sql "SELECT count(*) FROM ows_loot.sessions WHERE session_id = '$waiting'") -eq '0' -and (Sql "SELECT count(*) FROM ows_loot.container_items i LEFT JOIN ows_loot.containers c USING (container_id) WHERE c.container_id IS NULL") -eq '0') 'Something of a deleted run is left.'

    }

    if ($Part -ne 'Rules') {
    # ---- Item count: random play, with crashes at any point. Every item rolled must be in exactly one place.
    $count = { param($extra) Sql @"
SELECT definition_id || '=' || sum(quantity) FROM (
    SELECT definition_id, quantity FROM ows_inventory.items
    UNION ALL SELECT i.definition_id, i.quantity FROM ows_loot.container_items i WHERE NOT EXISTS (SELECT FROM ows_loot.sessions s
        JOIN ows_loot.session_items x USING (session_id) WHERE s.state = 'open' AND x.item_id = i.item_id AND NOT x.settled)
    UNION ALL SELECT i.definition_id, coalesce(l.returned_quantity, x.quantity) FROM ows_loot.session_items x
        JOIN ows_loot.sessions s USING (session_id) JOIN ows_loot.container_items i USING (item_id)
        LEFT JOIN ows_inventory.loot l ON l.customer_guid = s.customer_guid AND l.character_id = s.character_id AND l.reward_id = x.reward_id
        WHERE NOT x.settled AND (l.state IS NULL OR l.state = 'returned')) AS everything GROUP BY definition_id ORDER BY 1
"@ }
    $random = [Random]::new($Seed)
    $before = @{}
    foreach ($line in (& $count)) { $name, $number = $line.Split('='); $before[$name] = [int]$number }
    $players = @{}
    foreach ($character in $mara, $odo, $pim, $stranger) { $players[$character] = $null }
    $lost = @{ coin = 0; sword = 0; bread = 0 }
    $chests = @{} # Each container rolls 60 coins and one sword the first time.
    $gone = 0
    $restarts = 0
    function Settle-Run {
        foreach ($session in @((Must (Report @($mara, $odo, $pim, $stranger)) 'Restart').openSessions)) {
            Return-Items $session.characterId @($session.items | Where-Object mark -eq claimed)
            $null = Must (Loot Post "/sessions/$($session.sessionId)/hold") 'Hold'
        }
        Assert (@((Must (Report @($mara, $odo, $pim, $stranger)) 'Settled').openSessions).Count -eq 0) 'A restart left a session open.'
    }
    Settle-Run
    foreach ($step in 1..$RandomSteps) {
        $character = @($players.Keys)[$random.Next(4)]
        $session = $players[$character]
        $roll = $random.Next(100)
        if ($roll -lt 4) {
            # Everything stops and starts again, wherever each player was.
            $run = [guid]::NewGuid().ToString()
            $restarts++
            Settle-Run
            foreach ($key in @($players.Keys)) { $players[$key] = $null }
        } elseif (-not $session) {
            $list = Held $character
            if ($list.Count -gt 0) {
                Stage $character @($list | Where-Object { -not $_.staged })
                if ($roll -lt 60) { $null = Take $character $list[$random.Next($list.Count)] }
                elseif ($roll -lt 70) {
                    $item = $list[$random.Next($list.Count)]
                    Return-Items $character $item
                    if ($roll -lt 65) { # Otherwise it stopped before saying so.
                        $null = Held $character @($item.rewardId)
                        # The only way an item may disappear: its container is gone and the player gave it up.
                        if (-not $item.containerExists) { $lost[$item.definitionId] += $item.quantity }
                    }
                }
                continue
            }
            $key = "r$($random.Next(4))"
            $party = if ($character -ne $stranger) { Party $(if ($random.Next(2)) { 'lots' } else { 'leader' }) @{ weapons = $odo } }
            $opened = Open $character $key $party
            if ($opened.Status -eq 200) {
                $chests["$run/$key"] = $true
                $players[$character] = $opened.Json
                if ($roll -lt 90) { Stage $character $opened.Json.items }
            } elseif ($opened.Json.code -ne 'container_in_use') { throw "Open failed: $($opened.Json.code)" }
        } elseif ($roll -lt 50 -and $session.items.Count -gt 0) {
            $item = $session.items[$random.Next($session.items.Count)]
            $record = Request Get "$inventoryUrl/characters/$character/inventory/loot/$($item.rewardId)"
            if ($item.mark -ne 'claimed' -and $record.Status -eq 200) { $null = Take $character $item @('bag', 'purse')[$random.Next(2)] }
        } elseif ($roll -lt 58 -and $session.items.Count -gt 0) {
            $item = $session.items[$random.Next($session.items.Count)]
            $players[$character] = Must (Loot Post "/sessions/$($session.sessionId)/pass" @{ itemId = $item.itemId }) 'Pass'
        } elseif ($roll -lt 66 -and $session.items.Count -gt 0) {
            $given = Loot Post "/sessions/$($session.sessionId)/give" @{ itemId = $session.items[$random.Next($session.items.Count)].itemId; characterId = $pim }
            if ($given.Status -eq 200) { $players[$character] = $given.Json }
        } elseif ($roll -lt 90) {
            $null = Close $character $session
            $players[$character] = $null
        } else {
            Return-Items $character @($session.items | Where-Object mark -eq claimed)
            $null = Must (Loot Post "/sessions/$($session.sessionId)/hold") 'Hold'
            $players[$character] = $null
        }
    }
    $gave = [int](Sql "SELECT coalesce(sum(1), 0) FROM ows_loot.sessions WHERE state = 'held'")
    $now = @{}
    foreach ($line in (& $count)) { $name, $number = $line.Split('='); $now[$name] = [int]$number }
    foreach ($item in @(@('coin', 60), @('sword', 1))) {
        $expected = $before[$item[0]] + $item[1] * $chests.Count - $lost[$item[0]]
        Assert ($now[$item[0]] -eq $expected) "Seed ${Seed}: there are $($now[$item[0]]) of $($item[0]) and there should be $expected."
    }
    Write-Output "Random run, seed ${Seed}: $($chests.Count) containers, $restarts restarts, $gave sessions held at the end, given up for good: $($lost | ConvertTo-Json -Compress)."
    }

    Sql "UPDATE ows_inventory.owners SET closed = true WHERE character_id = $pim; DELETE FROM characters WHERE characterid = $pim;"
    Assert ((Sql "SELECT count(*) FROM ows_loot.container_items WHERE reserved_for = $pim") -eq '0' -and (Sql "SELECT count(*) FROM ows_loot.sessions WHERE character_id = $pim") -eq '0') 'A deleted character kept its loot.'
    Write-Output "$script:assertions loot assertions ($Part) passed with $PostgresImage and Redis 7."
}
catch {
    foreach ($file in Get-ChildItem -LiteralPath $logDir) { Get-Content -LiteralPath $file.FullName -Tail 25 }
    throw
}
finally {
    foreach ($process in $processes) { if (-not $process.HasExited) { Stop-Process -InputObject $process -Force; $process.WaitForExit() } }
    foreach ($container in $containers) { & docker stop -t 1 $container | Out-Null }
    Remove-Item -LiteralPath $logDir.FullName -Recurse
}
