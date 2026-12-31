param(
    [switch]$CopieDeTravail,
    [string]$Appli,
    [switch]$GarderDossier
)

$ErrorActionPreference = 'Continue'
$AncienEncodage = [Console]::OutputEncoding
[Console]::OutputEncoding = [Text.Encoding]::UTF8

$Source = Split-Path -Parent $PSScriptRoot
if (-not $Appli) { $Appli = Join-Path (Split-Path -Parent $Source) "Sully's Mii-Bongo\Sully's Mii-Bongo.exe" }
$ExeName = "Sully's Mii-Bongo.exe"
$StagedName = "Sully's Mii-Bongo.update.exe"
$PreviousName = "Sully's Mii-Bongo.previous.exe"
$Donnees = Join-Path $env:APPDATA "Sully's Mii-Bongo"
$Local = Join-Path $env:LOCALAPPDATA "Sully's Mii-Bongo"
$Reglages = Join-Path $Donnees 'settings.json'
$JournalMaj = Join-Path $Local 'mise-a-jour.log'
$JournalErr = Join-Path $Local 'erreurs.log'
$Rapport = Join-Path $Local 'verification-release.log'
$RunKey = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'
$RunNames = @("Sully's Mii-Bongo", 'MiiBongo')
$Travail = Join-Path $env:LOCALAPPDATA ('Temp\SullysMiiBongo-verif-' + (Get-Date -Format 'yyyyMMdd-HHmmss'))
$Sauvegarde = Join-Path $Travail 'sauvegarde'
$Debut = Get-Date
$Resultats = New-Object System.Collections.Generic.List[object]
$AncienneVersion = '0.9.0'

Add-Type -TypeDefinition @'
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
public static class FenetresVerif
{
    delegate bool EnumProc(IntPtr h, IntPtr l);
    [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc f, IntPtr l);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowText(IntPtr h, StringBuilder s, int n);
    public static string[] Visibles(int pid)
    {
        var list = new List<string>();
        EnumWindows((h, l) =>
        {
            uint p;
            GetWindowThreadProcessId(h, out p);
            if (p == pid && IsWindowVisible(h))
            {
                var sb = new StringBuilder(256);
                GetWindowText(h, sb, 256);
                if (sb.Length > 0) list.Add(sb.ToString());
            }
            return true;
        }, IntPtr.Zero);
        return list.ToArray();
    }
}
'@

function Add-Resultat([string]$Nom, [bool]$Ok, [string]$Detail = '') {
    $etat = if ($Ok) { 'OK' } else { 'ÉCHEC' }
    $Resultats.Add([pscustomobject]@{ Test = $Nom; Resultat = $etat; Detail = $Detail })
    $couleur = if ($Ok) { 'Green' } else { 'Red' }
    Write-Host ("[{0}] {1} {2}" -f $etat, $Nom, $Detail) -ForegroundColor $couleur
}

function Write-Etape([string]$Texte) {
    Write-Host ''
    Write-Host "== $Texte" -ForegroundColor Cyan
}

function Get-ExeVersion([string]$Chemin) {
    if (-not (Test-Path -LiteralPath $Chemin)) { return $null }
    $v = (Get-Item -LiteralPath $Chemin).VersionInfo
    return '{0}.{1}.{2}' -f $v.FileMajorPart, $v.FileMinorPart, $v.FileBuildPart
}

function Get-AppliProcess([string]$Chemin) {
    Get-Process -ErrorAction SilentlyContinue | Where-Object {
        $_.ProcessName -like 'Sully*' -and (-not $Chemin -or $_.Path -eq $Chemin)
    }
}

function Get-Port {
    $port = 7878
    if (Test-Path -LiteralPath $Reglages) {
        try {
            $p = ([IO.File]::ReadAllText($Reglages, [Text.Encoding]::UTF8) | ConvertFrom-Json).Port
            if ($p) { $port = [int]$p }
        } catch { }
    }
    return $port
}

function Wait-Status([string]$Version, [int]$Secondes = 40) {
    $fin = (Get-Date).AddSeconds($Secondes)
    while ((Get-Date) -lt $fin) {
        try {
            $s = (Invoke-WebRequest -UseBasicParsing -TimeoutSec 3 "http://localhost:$Port/api/status").Content | ConvertFrom-Json
            if (-not $Version -or $s.version -eq $Version) { return $s }
        } catch { }
        Start-Sleep -Milliseconds 500
    }
    return $null
}

function Stop-AppliProcess($Proc, [switch]$Doucement) {
    if (-not $Proc -or $Proc.HasExited) { return $true }
    if ($Doucement) {
        Start-Process -FilePath $Proc.Path -ArgumentList '--quitter' -Wait
        if ($Proc.WaitForExit(15000)) { return $true }
    }
    try { $Proc.Kill(); $Proc.WaitForExit(5000) | Out-Null } catch { }
    return $false
}

function Read-NewText([string]$Chemin, [long]$Depuis) {
    if (-not (Test-Path -LiteralPath $Chemin)) { return '' }
    $octets = [IO.File]::ReadAllBytes($Chemin)
    if ($octets.Length -le $Depuis) { return '' }
    return [Text.Encoding]::UTF8.GetString($octets, [int]$Depuis, $octets.Length - [int]$Depuis)
}

function Get-Taille([string]$Chemin) {
    if (Test-Path -LiteralPath $Chemin) { return (Get-Item -LiteralPath $Chemin).Length }
    return 0
}

function Publish-Appli([string]$Projet, [string]$Sortie, [string]$Version) {
    $arguments = @('publish', $Projet, '-c', 'Release', '-r', 'win-x64', '--self-contained', 'false', '-o', ($Sortie -replace "'", '%27'), '--nologo', '-v', 'q')
    if ($Version) { $arguments += "-p:Version=$Version" }
    $sortieDotnet = & dotnet @arguments 2>&1
    if ($LASTEXITCODE -ne 0) {
        $sortieDotnet | Select-Object -Last 30 | ForEach-Object { Write-Host $_ }
        return $false
    }
    return $true
}

New-Item -ItemType Directory -Force $Sauvegarde | Out-Null
$ReglagesExistaient = Test-Path -LiteralPath $Reglages
if ($ReglagesExistaient) { Copy-Item -LiteralPath $Reglages (Join-Path $Sauvegarde 'settings.json') }
$TailleMaj = Get-Taille $JournalMaj
$TailleErr = Get-Taille $JournalErr
foreach ($j in @($JournalMaj, $JournalErr)) {
    if (Test-Path -LiteralPath $j) { Copy-Item -LiteralPath $j (Join-Path $Sauvegarde (Split-Path -Leaf $j)) }
}
$RunAvant = @{}
foreach ($n in $RunNames) {
    $v = (Get-ItemProperty -Path $RunKey -Name $n -ErrorAction SilentlyContinue).$n
    if ($null -ne $v) { $RunAvant[$n] = $v }
}
$Port = Get-Port
$AppliTournait = @(Get-AppliProcess).Count -gt 0
$NouvelleVersion = $null
$texteMaj = ''
$texteErr = ''

try {
    Write-Etape 'Arrêt de l''appli en cours'
    foreach ($p in @(Get-AppliProcess)) { Stop-AppliProcess $p | Out-Null }
    Add-Resultat 'Appli arrêtée' (@(Get-AppliProcess).Count -eq 0)

    Write-Etape 'Copie propre du code'
    $Src = Join-Path $Travail 'source'
    if ($CopieDeTravail) {
        $fichiers = & git -C $Source -c core.quotepath=false ls-files -co --exclude-standard
        foreach ($f in $fichiers) {
            $depuis = Join-Path $Source $f
            if (-not (Test-Path -LiteralPath $depuis -PathType Leaf)) { continue }
            $vers = Join-Path $Src $f
            New-Item -ItemType Directory -Force (Split-Path -Parent $vers) | Out-Null
            Copy-Item -LiteralPath $depuis $vers
        }
        Write-Host 'Copie de travail : changements non commités inclus.' -ForegroundColor Yellow
    } else {
        & git clone --quiet $Source $Src 2>&1 | Out-Null
        if (@(& git -C $Source status --porcelain).Count -gt 0) {
            Write-Host 'Attention : des changements ne sont pas commités et ne sont pas testés (option -CopieDeTravail pour les inclure).' -ForegroundColor Yellow
        }
    }
    $Projet = Join-Path $Src 'SullysMiiBongo.csproj'
    Add-Resultat 'Copie propre' (Test-Path -LiteralPath $Projet) $Src
    if (-not (Test-Path -LiteralPath $Projet)) { throw 'copie du code impossible' }
    $NouvelleVersion = ([xml](Get-Content -Raw -Encoding UTF8 -LiteralPath $Projet)).Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1

    Write-Etape "Compilation de la version $NouvelleVersion"
    $Nouveau = Join-Path $Travail "nouvelle\Sully's Mii-Bongo"
    $ok = Publish-Appli $Projet $Nouveau ''
    $NouvelExe = Join-Path $Nouveau $ExeName
    Add-Resultat 'Compilation' ($ok -and (Test-Path -LiteralPath $NouvelExe)) $Nouveau
    if (-not (Test-Path -LiteralPath $NouvelExe)) { throw 'compilation impossible' }
    $tous = @(Get-ChildItem -LiteralPath $Nouveau -Recurse -File)
    $interdits = @($tous | Where-Object { $_.Name -match '(?i)clown|outlast|gobelin|goblin' -or $_.FullName -like '*\Personnage\Personnage.json' })
    Add-Resultat 'Aucun fichier personnel dans la publication' ($interdits.Count -eq 0) (($interdits | ForEach-Object { $_.Name }) -join ', ')
    Add-Resultat 'Fichiers publiés' $true ("{0} fichiers, exe {1:N1} Mo" -f $tous.Count, ((Get-Item -LiteralPath $NouvelExe).Length / 1MB))

    Write-Etape 'Lancement et état'
    $proc = Start-Process -FilePath $NouvelExe -WorkingDirectory $Nouveau -PassThru
    $etat = Wait-Status $NouvelleVersion
    Add-Resultat 'api/status répond' ($null -ne $etat) $(if ($etat) { "version $($etat.version), mode $($etat.mode)" } else { "http://localhost:$Port/api/status muet" })

    Write-Etape 'Ouverture des Réglages (deuxième lancement)'
    $second = Start-Process -FilePath $NouvelExe -WorkingDirectory $Nouveau -PassThru
    $secondFini = $second.WaitForExit(15000)
    Add-Resultat 'Le deuxième lancement passe la main' $secondFini
    $pret = $false
    $fin = (Get-Date).AddSeconds(25)
    while ((Get-Date) -lt $fin -and -not $pret) {
        $e = Wait-Status $NouvelleVersion 3
        if ($e -and $e.reglagesPrets) { $pret = $true } else { Start-Sleep -Milliseconds 500 }
    }
    $fenetres = @([FenetresVerif]::Visibles($proc.Id))
    Add-Resultat 'Réglages ouverts et chargés' ($pret -and @($fenetres | Where-Object { $_ -like '*glages*' }).Count -gt 0) ($fenetres -join ' | ')
    Start-Sleep -Seconds 4
    Add-Resultat 'Toujours en marche après les Réglages' (-not $proc.HasExited -and $null -ne (Wait-Status $NouvelleVersion 5))
    Add-Resultat 'Fermeture propre (--quitter)' (Stop-AppliProcess $proc -Doucement)

    Write-Etape 'Erreur inattendue : journal au lieu d''une fenêtre'
    $env:SULLYS_MII_BONGO_TEST = 'erreur-interface'
    try { $proc = Start-Process -FilePath $NouvelExe -WorkingDirectory $Nouveau -PassThru }
    finally { Remove-Item Env:\SULLYS_MII_BONGO_TEST -ErrorAction SilentlyContinue }
    Wait-Status $NouvelleVersion | Out-Null
    Start-Sleep -Seconds 7
    $vivant = -not $proc.HasExited -and $null -ne (Wait-Status $NouvelleVersion 5)
    $note = (Read-NewText $JournalErr $TailleErr) -match 'erreur de test volontaire'
    $fenetres = @([FenetresVerif]::Visibles($proc.Id))
    Add-Resultat 'Erreur notée dans erreurs.log, appli toujours en marche' ($vivant -and $note) ($fenetres -join ' | ')
    Add-Resultat 'Fermeture propre après une erreur' (Stop-AppliProcess $proc -Doucement)

    Write-Etape "Compilation d'une fausse ancienne version ($AncienneVersion)"
    $Ancien = Join-Path $Travail "ancienne\Sully's Mii-Bongo"
    $ok = Publish-Appli $Projet $Ancien $AncienneVersion
    Add-Resultat 'Fausse ancienne version' ($ok -and (Get-ExeVersion (Join-Path $Ancien $ExeName)) -eq $AncienneVersion)

    $Maj = Join-Path $Travail "installee\Sully's Mii-Bongo"
    New-Item -ItemType Directory -Force $Maj | Out-Null
    Copy-Item -Path (Join-Path $Ancien '*') -Destination $Maj -Recurse
    $Cible = Join-Path $Maj $ExeName
    $Staged = Join-Path $Maj $StagedName
    $Prec = Join-Path $Maj $PreviousName

    Write-Etape 'Mise à jour complète avec une ancienne appli bloquée'
    $vieux = Start-Process -FilePath $Cible -WorkingDirectory $Maj -PassThru
    Add-Resultat 'Ancienne version lancée' ($null -ne (Wait-Status $AncienneVersion))
    Copy-Item -LiteralPath $NouvelExe $Staged
    $t0 = Get-Date
    $fini = Start-Process -FilePath $Staged -ArgumentList "--finish-update $($vieux.Id)" -WorkingDirectory $Maj -PassThru
    $finiOk = $fini.WaitForExit(120000)
    $duree = [int]((Get-Date) - $t0).TotalSeconds
    Add-Resultat 'Installation terminée' $finiOk "$duree s (l'ancienne appli bloquée est arrêtée au bout de 20 s)"
    Add-Resultat 'Ancienne appli arrêtée' $vieux.HasExited
    Add-Resultat 'Nouvelle version en place' ((Get-ExeVersion $Cible) -eq $NouvelleVersion) (Get-ExeVersion $Cible)
    Add-Resultat 'Version précédente gardée' ((Get-ExeVersion $Prec) -eq $AncienneVersion) $PreviousName
    $etat = Wait-Status $NouvelleVersion
    Add-Resultat 'Nouvelle version démarrée' ($null -ne $etat)
    Start-Sleep -Seconds 12
    Add-Resultat 'Fichier de mise à jour nettoyé' (-not (Test-Path -LiteralPath $Staged))
    $texte = Read-NewText $JournalMaj $TailleMaj
    Add-Resultat 'Journal : « bien démarrée »' ($texte -match "version $([regex]::Escape($NouvelleVersion)) bien d")

    Write-Etape 'Retour manuel à la version précédente'
    $nouveauProc = @(Get-AppliProcess $Cible) | Select-Object -First 1
    Copy-Item -LiteralPath $Cible $Staged -Force
    $fini = Start-Process -FilePath $Staged -ArgumentList "--finish-rollback $($nouveauProc.Id)" -WorkingDirectory $Maj -PassThru
    Add-Resultat 'Retour terminé' ($fini.WaitForExit(90000))
    Add-Resultat 'Ancienne version remise' ((Get-ExeVersion $Cible) -eq $AncienneVersion) (Get-ExeVersion $Cible)
    Add-Resultat 'Version récente gardée comme précédente' ((Get-ExeVersion $Prec) -eq $NouvelleVersion) (Get-ExeVersion $Prec)
    Add-Resultat 'Ancienne version redémarrée' ($null -ne (Wait-Status $AncienneVersion))

    Write-Etape 'Nouvelle version qui plante au lancement : retour automatique'
    $vieux = @(Get-AppliProcess $Cible) | Select-Object -First 1
    Start-Sleep -Seconds 2
    Copy-Item -LiteralPath $NouvelExe $Staged -Force
    $env:SULLYS_MII_BONGO_TEST = 'crash-after-update'
    try {
        $fini = Start-Process -FilePath $Staged -ArgumentList "--finish-update $($vieux.Id)" -WorkingDirectory $Maj -PassThru
        $finiOk = $fini.WaitForExit(150000)
    } finally {
        Remove-Item Env:\SULLYS_MII_BONGO_TEST -ErrorAction SilentlyContinue
    }
    Add-Resultat 'Installation terminée' $finiOk
    Add-Resultat 'Ancienne version remise automatiquement' ((Get-ExeVersion $Cible) -eq $AncienneVersion) (Get-ExeVersion $Cible)
    Add-Resultat 'Ancienne version relancée' ($null -ne (Wait-Status $AncienneVersion))
    $texte = Read-NewText $JournalMaj $TailleMaj
    Add-Resultat 'Journal : retour noté' ($texte -match "retour . la version $([regex]::Escape($AncienneVersion))")
    $dernier = @(Get-AppliProcess $Cible) | Select-Object -First 1
    Add-Resultat 'Fermeture propre de l''ancienne version' (Stop-AppliProcess $dernier -Doucement)

    Write-Etape 'Journal d''événements Windows'
    $evenements = @(Get-WinEvent -FilterHashtable @{ LogName = 'Application'; StartTime = $Debut } -ErrorAction SilentlyContinue |
        Where-Object { $_.ProviderName -in @('Application Error', '.NET Runtime', 'Windows Error Reporting', 'Application Hang') -and $_.Message -match 'Sully' })
    Add-Resultat 'Aucun plantage dans le journal Windows' ($evenements.Count -eq 0) (($evenements | ForEach-Object { "$($_.TimeCreated) $($_.ProviderName) : " + ($_.Message -split "`n")[0] }) -join ' / ')
}
catch {
    Add-Resultat 'Vérification interrompue' $false $_.Exception.Message
}
finally {
    Write-Etape 'Remise en état'
    Remove-Item Env:\SULLYS_MII_BONGO_TEST -ErrorAction SilentlyContinue
    foreach ($p in @(Get-AppliProcess | Where-Object { $_.Path -like "$Travail*" })) { Stop-AppliProcess $p | Out-Null }
    $texteMaj = Read-NewText $JournalMaj $TailleMaj
    $texteErr = Read-NewText $JournalErr $TailleErr
    $autres = (($texteErr -split '(\r?\n){2,}') | Where-Object { $_.Trim() -and $_ -notmatch 'erreur de test volontaire' }) -join "`n"
    if ($autres.Trim()) { Add-Resultat 'Aucune erreur dans erreurs.log' $false ($autres.Trim() -split "`n" | Select-Object -First 1) }
    else { Add-Resultat 'Aucune erreur dans erreurs.log' $true }
    if ($ReglagesExistaient) { Copy-Item -LiteralPath (Join-Path $Sauvegarde 'settings.json') $Reglages -Force }
    elseif (Test-Path -LiteralPath $Reglages) { Remove-Item -LiteralPath $Reglages }
    foreach ($j in @($JournalMaj, $JournalErr)) {
        $copie = Join-Path $Sauvegarde (Split-Path -Leaf $j)
        if (Test-Path -LiteralPath $copie) { Copy-Item -LiteralPath $copie $j -Force }
        elseif (Test-Path -LiteralPath $j) { Remove-Item -LiteralPath $j }
    }
    foreach ($n in $RunNames) {
        if ($RunAvant.ContainsKey($n)) { Set-ItemProperty -Path $RunKey -Name $n -Value $RunAvant[$n] }
        else { Remove-ItemProperty -Path $RunKey -Name $n -ErrorAction SilentlyContinue }
    }
    Add-Resultat 'Réglages, journaux et démarrage Windows restaurés' $true
    if (Test-Path -LiteralPath $Appli) {
        Start-Process -FilePath $Appli -WorkingDirectory (Split-Path -Parent $Appli)
        Write-Host "Appli relancée : $Appli"
    }
    $echecs = @($Resultats | Where-Object { $_.Resultat -ne 'OK' }).Count
    $lignes = @("Vérification de Sully's Mii-Bongo $NouvelleVersion, $Debut", '')
    $lignes += $Resultats | ForEach-Object { "[{0}] {1} {2}" -f $_.Resultat, $_.Test, $_.Detail }
    $lignes += @('', '--- mise-a-jour.log pendant le test ---', $texteMaj, '--- erreurs.log pendant le test ---', $texteErr)
    New-Item -ItemType Directory -Force $Local | Out-Null
    [IO.File]::WriteAllLines($Rapport, [string[]]$lignes, (New-Object Text.UTF8Encoding $true))
    if ($echecs -eq 0 -and -not $GarderDossier) {
        Add-Type -AssemblyName Microsoft.VisualBasic
        try { [Microsoft.VisualBasic.FileIO.FileSystem]::DeleteDirectory($Travail, 'OnlyErrorDialogs', 'SendToRecycleBin') } catch { }
    } else {
        Write-Host "Dossier de test gardé : $Travail"
    }
    [Console]::OutputEncoding = $AncienEncodage
    Write-Host ''
    if ($echecs -eq 0) { Write-Host "Tout est bon : la version $NouvelleVersion peut être publiée." -ForegroundColor Green }
    else { Write-Host "$echecs vérification(s) en échec : ne publiez pas cette version." -ForegroundColor Red }
    Write-Host "Rapport : $Rapport"
}
if (@($Resultats | Where-Object { $_.Resultat -ne 'OK' }).Count -gt 0) { exit 1 }
exit 0
