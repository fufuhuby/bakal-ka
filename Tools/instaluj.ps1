# Nainstaluje aplikaci do připojených brýlí a přidělí jim písmeno.
#
#   .\Tools\instaluj.ps1 -Bryle B
#   .\Tools\instaluj.ps1 -Bryle B -Apk Builds\BP_MRAssembly_v18.apk
#   .\Tools\instaluj.ps1 -Bryle B -JenPismeno      (bez instalace, jen změna písmene)
#
# PROČ PÍSMENO: všechny brýle mají stejný build a každé si počítají ID
# participanta samy od jedničky. S písmenem dávají brýle A ID A01, A02…,
# brýle B ID B01, B02…, takže se dva lidé nikdy nesejdou pod jedním ID.
# Písmeno leží v souboru bryle.txt vedle dat aplikace; aktualizace (install -r)
# ho nesmaže, odinstalace ano.
#
# Každé brýle musí mít JINÉ písmeno. X je vyhrazené pro Unity editor.

param(
    [Parameter(Mandatory = $true)][string]$Bryle,
    [string]$Apk,
    [switch]$JenPismeno
)

$ErrorActionPreference = "Stop"
$balik = "cz.cvut.bp.mrassembly"
$slozka = "/sdcard/Android/data/$balik/files"
$adb = "C:\Program Files\Unity\Hub\Editor\6000.5.0f1\Editor\Data\PlaybackEngines\AndroidPlayer\SDK\platform-tools\adb.exe"
$koren = Split-Path $PSScriptRoot -Parent

$Bryle = $Bryle.Trim().ToUpperInvariant()
if ($Bryle -notmatch '^[A-Z]$' -or $Bryle -eq 'X') {
    Write-Host "Písmeno musí být jedno z A–Z kromě X (to patří editoru)." -ForegroundColor Red
    exit 1
}

$zarizeni = @(& $adb devices | Select-String "\tdevice$")
if ($zarizeni.Count -eq 0) { Write-Host "Brýle nejsou připojené (adb devices nic nevidí)." -ForegroundColor Red; exit 1 }
if ($zarizeni.Count -gt 1) { Write-Host "Připojené je víc zařízení. Nech připojené jen jedny brýle." -ForegroundColor Red; exit 1 }

if (-not $JenPismeno) {
    if (-not $Apk) {
        $Apk = Get-ChildItem (Join-Path $koren "Builds") -Filter "BP_MRAssembly_v*.apk" |
            Sort-Object LastWriteTime -Descending | Select-Object -First 1 -ExpandProperty FullName
    }
    if (-not $Apk -or -not (Test-Path $Apk)) { Write-Host "APK nenalezeno." -ForegroundColor Red; exit 1 }

    Write-Host "Instaluji $(Split-Path $Apk -Leaf) …"
    $vystup = & $adb install -r $Apk 2>&1
    if (($vystup | Out-String) -notmatch "Success") { Write-Host $vystup -ForegroundColor Red; exit 1 }
}

# Složku dat musí založit aplikace sama. Kdyby ji založil adb, patřila by
# jinému uživateli a aplikace by do ní nemusela smět zapisovat.
$existuje = (& $adb shell "[ -d $slozka ] && echo ano" 2>$null) -join ""
if ($existuje -ne "ano") {
    Write-Host "Spouštím aplikaci poprvé, aby si založila složku pro data …"
    & $adb shell monkey -p $balik -c android.intent.category.LAUNCHER 1 | Out-Null
    for ($i = 0; $i -lt 30; $i++) {
        Start-Sleep -Seconds 1
        if (((& $adb shell "[ -d $slozka ] && echo ano" 2>$null) -join "") -eq "ano") { break }
    }
    & $adb shell am force-stop $balik
    if (((& $adb shell "[ -d $slozka ] && echo ano" 2>$null) -join "") -ne "ano") {
        Write-Host "Aplikace si složku nezaložila. Spusť ji v brýlích ručně jednou a skript pusť znovu s -JenPismeno." -ForegroundColor Red
        exit 1
    }
}

$puvodni = (& $adb shell "cat $slozka/bryle.txt 2>/dev/null") -join ""
& $adb shell "echo $Bryle > $slozka/bryle.txt"
$kontrola = ((& $adb shell "cat $slozka/bryle.txt") -join "").Trim()
if ($kontrola -ne $Bryle) { Write-Host "Zápis písmene se nepovedl (čtu '$kontrola')." -ForegroundColor Red; exit 1 }

# Běžící aplikace si písmeno načte až po restartu.
& $adb shell am force-stop $balik

$serial = ($zarizeni[0].ToString() -split "\t")[0]
Write-Host ""
if ($puvodni -and $puvodni.Trim() -ne $Bryle) {
    Write-Host "POZOR: brýle měly písmeno $($puvodni.Trim()), teď mají $Bryle." -ForegroundColor Yellow
}
Write-Host "Hotovo: brýle $serial mají písmeno $Bryle. ID participantů budou $($Bryle)01, $($Bryle)02, …" -ForegroundColor Green
Write-Host "Nalep si na brýle štítek s písmenem $Bryle."
