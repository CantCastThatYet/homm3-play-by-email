# Run from PowerShell. Passwords and recovery codes are prompted for privately.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][Uri]$Server,
    [Parameter(Mandatory)][string]$Name,
    [Parameter(Mandatory)][ValidateSet('RecoveryCode', 'ChangePassword', 'Recover', 'Games', 'Archive')][string]$Action,
    [Guid]$GameId
)
$ErrorActionPreference = 'Stop'
if (-not $Server.IsAbsoluteUri -or $Server.UserInfo -or $Server.Query -or $Server.Fragment -or
    ($Server.Scheme -ne 'https' -and -not ($Server.Scheme -eq 'http' -and $Server.IsLoopback))) {
    throw 'Use the HTTPS server address. HTTP is allowed only on this computer.'
}
if ($Action -eq 'Archive' -and (!$GameId -or $GameId -eq [Guid]::Empty)) {
    throw 'Specify -GameId with the ID from the Games action.'
}
$base = $Server.AbsoluteUri.TrimEnd('/') + '/api'
function Read-PrivateValue([string]$Prompt) {
    $value = Read-Host $Prompt -AsSecureString
    try { return [Net.NetworkCredential]::new('', $value).Password }
    finally { $value.Dispose() }
}
function Invoke-HeroesPost([string]$Path, [hashtable]$Body, [string]$Token) {
    $request = @{ Uri = "$base/$Path"; MaximumRedirection = 0; TimeoutSec = 30; ErrorAction = 'Stop' }
    if ($Token) { $request.Headers = @{ Authorization = "Bearer $Token" } }
    if ($null -ne $Body) {
        $request.Method = 'Post'
        $request.ContentType = 'application/json; charset=utf-8'
        $request.Body = [Text.Encoding]::UTF8.GetBytes(($Body | ConvertTo-Json -Compress))
    }
    Invoke-RestMethod @request
}
if ($Action -eq 'Recover') { $code = Read-PrivateValue 'Recovery code' }
else { $password = Read-PrivateValue 'Current password' }
if ($Action -in 'ChangePassword', 'Recover') {
    $new = Read-PrivateValue 'New password (6 to 128 characters)'
    if ($new -cne (Read-PrivateValue 'Repeat new password')) { throw 'The passwords differ.' }
    if ($Action -eq 'Recover') {
        Invoke-HeroesPost 'account/recover' @{ name = $Name; recoveryCode = $code; newPassword = $new }
    } else {
        Invoke-HeroesPost 'account/change-password' @{ name = $Name; currentPassword = $password; newPassword = $new }
    }
    Write-Host 'Password changed. Sign in again and save a new recovery code.'
    return
}
$login = @{ name = $Name; password = $password }
if ($Action -eq 'RecoveryCode') {
    $issued = Invoke-HeroesPost 'account/recovery-code' $login
    Write-Host 'Keep this single-use code private. It replaces any previous code.'
    Write-Host $issued.code
    return
}
$session = Invoke-HeroesPost 'account/sign-in' $login
try {
    $games = Invoke-HeroesPost 'relay/games' $null $session.token
    if ($Action -eq 'Games') {
        $games | Select-Object id, name, captureDate, state, liveClients, players
        return
    }
    $game = $games | Where-Object { $_.id -eq $GameId }
    if (!$game) { throw 'This game is not on your list.' }
    if (!$game.started -or $game.liveClients) { throw 'All players must leave the started game first.' }
    Write-Host "Archive $($game.name) ($GameId) for all players? Only the server operator can restore it."
    if ((Read-Host 'Type ARCHIVE to proceed') -cne 'ARCHIVE') { return }
    Invoke-HeroesPost "relay/games/$GameId/archive" @{} $session.token
    Write-Host 'Game archived.'
} finally {
    Invoke-HeroesPost 'account/sign-out' @{} $session.token
}
