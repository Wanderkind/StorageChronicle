#Requires -Version 5.1
param([switch]$Dispatch, [switch]$Status)

function ConvertFrom-DiskJanitorSchedule([string]$Value) {
    if ($Value -cnotmatch '\A([01]):([1-9][0-9]{0,3})\z' -or [int]$Matches[2] -gt 1440) {
        throw 'DiskJanitor check interval must be between 1 and 1,440 minutes.'
    }
    @{ Enabled = $Matches[1] -eq '1'; Minutes = [int]$Matches[2] }
}

# --- Side-effect-free policy decisions, shared with Invoke-DiskJanitor.ps1 ------------------------

# Scheduled band. At or above the preventive trigger nothing runs; from the urgent trigger (inclusive) up
# to the preventive trigger cleanup waits for AC power and idle time; below the urgent trigger it runs at
# once. Equal triggers leave no preventive band. Mirrors ScheduledPolicy.Band in StorageChronicle.Core.
function Get-DiskJanitorBand([long]$Free, [long]$Urgent, [long]$Preventive) {
    if ($Free -ge $Preventive) { return 'AboveTrigger' }
    if ($Free -ge $Urgent) { return 'Preventive' }
    return 'Urgent'
}

# Preventive cleanup needs AC power and at least 10 minutes of verified idle time. Unknown power or idle
# state defers; an idle counter that wrapped is not trusted.
function Get-PowerDeferralReason([bool]$PowerKnown, [int]$AcLine, [bool]$IdleKnown, [uint32]$IdleMilliseconds) {
    if (-not $PowerKnown -or $AcLine -eq 255) { return 'AC power status unavailable' }
    if ($AcLine -ne 1) { return 'running on battery' }
    if (-not $IdleKnown) { return 'keyboard and mouse idle time unavailable' }
    if ($IdleMilliseconds -gt [int]::MaxValue -or $IdleMilliseconds -lt 600000) {
        return 'interactive session has less than 10 minutes of verified idle time'
    }
}

# Cache steps wait 24 hours after they last removed something, or 1 hour below the urgent threshold.
# The boundary itself is no longer cooling down.
function Get-CooldownReason([string]$LastRun, [DateTimeOffset]$Now, [long]$Available, [long]$UrgentThreshold) {
    if (-not $LastRun) { return }
    $hours = if ($Available -lt $UrgentThreshold) { 1 } else { 24 }
    $next = [DateTimeOffset]::Parse($LastRun, [Globalization.CultureInfo]::InvariantCulture).AddHours($hours)
    if ($next -gt $Now) { return "$hours-hour cooldown until $($next.ToLocalTime().ToString('yyyy-MM-dd HH:mm:ss zzz'))" }
}

function Test-DiskJanitorInterval([datetime]$Now, $Schedule, $Last) {
    if (-not $Schedule -or -not $Schedule.Enabled) { return $false }
    if ($null -eq $Last) { return $true }
    $minTicks = ([long]$Schedule.Minutes * 60L - 5L) * [TimeSpan]::TicksPerSecond
    return (($Now.Ticks - $Last.Ticks) -ge $minTicks)
}

# Mirror DiskJanitorSchedule.NextCheckUtc. A retry may advance a valid deadline
# only when the regular schedule and the next sign-in slot are representable.
function Get-DiskJanitorRegularDeadline([datetime]$SignIn, $Schedule, $Last) {
    if (-not $Schedule -or -not $Schedule.Enabled) { return $null }
    $interval = [TimeSpan]::FromMinutes($Schedule.Minutes)
    $next = Add-DiskJanitorSpanSafe $SignIn $interval
    if ($null -eq $next -or $null -eq $Last) { return $next }
    $afterLast = Add-DiskJanitorSpanSafe $Last ($interval - [TimeSpan]::FromSeconds(5))
    if ($null -eq $afterLast) { return $null }
    if ($afterLast -gt $next) { $next = $afterLast }
    if ($Last -ge $SignIn) {
        [long]$remainder = 0
        $null = [Math]::DivRem([long]($Last.Ticks - $SignIn.Ticks), $interval.Ticks, [ref]$remainder)
        $boundary = Add-DiskJanitorSpanSafe $Last ([TimeSpan]::FromTicks($interval.Ticks - $remainder))
        if ($null -eq $boundary) { return $null }
        if ($boundary -gt $next) { $next = $boundary }
    }
    return $next
}

function Test-DiskJanitorDue([datetime]$SignIn, [datetime]$Now, $Schedule, $Last) {
    $deadline = Get-DiskJanitorRegularDeadline $SignIn $Schedule $Last
    return ($null -ne $deadline -and $Now -ge $deadline)
}

# System and Data, then every enrolled drive with a schedule value, in a stable order.
function Get-DiskJanitorDriveKeys($Key) {
    $keys = [Collections.Generic.List[string]]::new()
    $keys.Add('System')
    $keys.Add('Data')
    foreach ($name in @($Key.GetValueNames() | Sort-Object)) {
        if ($name -cmatch '\A(Volume[0-9a-f]{16})Schedule(?:State)?\z' -and -not $keys.Contains($Matches[1])) {
            $keys.Add($Matches[1])
        }
    }
    return ,$keys
}

# Authoritative per-drive schedule and dispatch state:
#   <Drive>ScheduleState        String coherent version-2 JSON record containing schedule enablement/interval,
#                                      per-drive generation, timing anchor, last success/outcome, active or
#                                      terminal attempt, and any generation/session/attempt-bound retry.
# Compatibility values kept synchronized for the windowless launcher, status readers and rollback:
#   <Drive>Schedule             String explicit '0:M' or '1:M' flag (must match ScheduleState when scheduleBound)
#   <Drive>LastAutomaticCheck   QWord  timing anchor
#   <Drive>LastAttempt          QWord  when the last dispatch attempt started
#   <Drive>LastAttemptId        String unique ID of that attempt
#   <Drive>LastSuccessfulCheck  QWord  when the last check completed successfully (never inferred)
#   <Drive>LastOutcome          String outcome: reason (bounded)
#   <Drive>NextRetry            QWord  mirrored only when a bound retry is active; never authoritative alone
#   <Drive>RetryCount           DWord  mirrored only when a bound retry is active; never authoritative alone
$DiskJanitorRetryMinutes = @(5, 15)
$DiskJanitorScheduleStateVersion = 2
$DiskJanitorMaxFileTimeUtc = 2650467743999999999L
$DiskJanitorTransientWin32Codes = @(32, 33, 170, 258, 1460)
# PowerShell's case-sensitive operators still compare culturally and can ignore
# embedded nulls. Use ordinal equality for all persisted authorization fields.
$DiskJanitorRetryAllowedKeys = [Collections.Generic.HashSet[string]]::new(
    [string[]]@('dueFileTimeUtc', 'ordinal', 'issuingAttemptId', 'generation', 'sessionFileTimeUtc', 'drive'),
    [StringComparer]::Ordinal)

function Test-DiskJanitorDriveKey([string]$Drive) {
    if ([string]::IsNullOrEmpty($Drive)) { return $false }
    return $Drive -cmatch '\A(?:System|Data|Volume[0-9a-f]{16})\z'
}

function ConvertTo-ValidUtcDateTime($Value) {
    if ($Value -isnot [datetime]) { return $null }
    try {
        $utc = if ($Value.Kind -eq [DateTimeKind]::Unspecified) {
            [datetime]::SpecifyKind($Value, [DateTimeKind]::Utc)
        } else {
            $Value.ToUniversalTime()
        }
        $ft = $utc.ToFileTimeUtc()
        if ($ft -gt 0 -and $ft -le $DiskJanitorMaxFileTimeUtc) { return $utc }
    } catch { }
    return $null
}

function Add-DiskJanitorSpanSafe([datetime]$Utc, [TimeSpan]$Span) {
    $delta = $Span.Ticks
    if ($delta -gt 0 -and $Utc.Ticks -gt ([datetime]::MaxValue.Ticks - $delta)) { return $null }
    if ($delta -lt 0 -and $Utc.Ticks -lt ([datetime]::MinValue.Ticks - $delta)) { return $null }
    return (ConvertTo-ValidUtcDateTime ([datetime]::new($Utc.Ticks + $delta, [DateTimeKind]::Utc)))
}

function Add-DiskJanitorMinutesSafe([datetime]$Utc, [int]$Minutes) {
    return (Add-DiskJanitorSpanSafe $Utc ([TimeSpan]::FromMinutes($Minutes)))
}

function Ensure-DiskJanitorStrictJson {
    if ('DiskJanitor.StrictJson' -as [type]) { return }
    Add-Type -TypeDefinition @'
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace DiskJanitor
{
    public sealed class StrictJsonObject
    {
        public Dictionary<string, object> Properties { get; private set; }
        public bool HasDuplicateKey { get; set; }
        public StrictJsonObject() { Properties = new Dictionary<string, object>(StringComparer.Ordinal); }
    }

    public sealed class StrictJsonArray
    {
        public List<object> Items { get; private set; }
        public StrictJsonArray() { Items = new List<object>(); }
    }

    public sealed class StrictJson
    {
        private static readonly Encoding StrictUtf8 = new UTF8Encoding(false, true);
        private readonly string _text;
        private int _pos;

        private StrictJson(string text) { _text = text; _pos = 0; }

        public static object Parse(string text)
        {
            if (text == null) throw new FormatException("JSON is null.");
            var parser = new StrictJson(text);
            parser.SkipWhitespace();
            object value = parser.ReadValue(0);
            parser.SkipWhitespace();
            if (parser._pos != parser._text.Length)
                throw new FormatException("Unexpected trailing characters in JSON.");
            return value;
        }

        private void SkipWhitespace()
        {
            while (_pos < _text.Length)
            {
                char c = _text[_pos];
                if (c == ' ' || c == '\t' || c == '\r' || c == '\n') _pos++;
                else break;
            }
        }

        private object ReadValue(int depth)
        {
            if (_pos >= _text.Length) throw new FormatException("Unexpected end of JSON.");
            char c = _text[_pos];
            // Match JsonDocument.MaxDepth. The root is container 1 and opening
            // container 33 is invalid even when it has no child values.
            if (depth >= 32 && (c == '{' || c == '['))
                throw new FormatException("JSON nesting too deep.");
            switch (c)
            {
                case '{': return ReadObject(depth + 1);
                case '[': return ReadArray(depth + 1);
                case '"': return ReadString();
                case 't': ExpectLiteral("true"); return true;
                case 'f': ExpectLiteral("false"); return false;
                case 'n': ExpectLiteral("null"); return null;
                default:
                    if (c == '-' || (c >= '0' && c <= '9')) return ReadNumber();
                    throw new FormatException("Unexpected token in JSON.");
            }
        }

        private StrictJsonObject ReadObject(int depth)
        {
            _pos++; // '{'
            var obj = new StrictJsonObject();
            SkipWhitespace();
            if (_pos < _text.Length && _text[_pos] == '}') { _pos++; return obj; }
            while (true)
            {
                SkipWhitespace();
                if (_pos >= _text.Length || _text[_pos] != '"')
                    throw new FormatException("Expected double-quoted property name.");
                string key = ReadString();
                SkipWhitespace();
                if (_pos >= _text.Length || _text[_pos] != ':')
                    throw new FormatException("Expected ':' after property name.");
                _pos++;
                SkipWhitespace();
                object val = ReadValue(depth);
                if (obj.Properties.ContainsKey(key))
                    obj.HasDuplicateKey = true;
                obj.Properties[key] = val;
                SkipWhitespace();
                if (_pos >= _text.Length) throw new FormatException("Unterminated JSON object.");
                if (_text[_pos] == ',') { _pos++; continue; }
                if (_text[_pos] == '}') { _pos++; return obj; }
                throw new FormatException("Expected ',' or '}' in JSON object.");
            }
        }

        private StrictJsonArray ReadArray(int depth)
        {
            _pos++; // '['
            var arr = new StrictJsonArray();
            SkipWhitespace();
            if (_pos < _text.Length && _text[_pos] == ']') { _pos++; return arr; }
            while (true)
            {
                SkipWhitespace();
                arr.Items.Add(ReadValue(depth));
                SkipWhitespace();
                if (_pos >= _text.Length) throw new FormatException("Unterminated JSON array.");
                if (_text[_pos] == ',') { _pos++; continue; }
                if (_text[_pos] == ']') { _pos++; return arr; }
                throw new FormatException("Expected ',' or ']' in JSON array.");
            }
        }

        private string ReadString()
        {
            _pos++; // '"'
            var sb = new StringBuilder();
            while (_pos < _text.Length)
            {
                char c = _text[_pos++];
                if (c == '"')
                {
                    string value = sb.ToString();
                    // Validate the decoded UTF-16, including escaped surrogate pairs.
                    StrictUtf8.GetByteCount(value);
                    return value;
                }
                if (c < 0x20) throw new FormatException("Unescaped control character in JSON string.");
                if (c == '\\')
                {
                    if (_pos >= _text.Length) throw new FormatException("Unterminated escape sequence.");
                    char esc = _text[_pos++];
                    switch (esc)
                    {
                        case '"': sb.Append('"'); break;
                        case '\\': sb.Append('\\'); break;
                        case '/': sb.Append('/'); break;
                        case 'b': sb.Append('\b'); break;
                        case 'f': sb.Append('\f'); break;
                        case 'n': sb.Append('\n'); break;
                        case 'r': sb.Append('\r'); break;
                        case 't': sb.Append('\t'); break;
                        case 'u':
                            if (_pos + 4 > _text.Length) throw new FormatException("Incomplete unicode escape.");
                            string hex = _text.Substring(_pos, 4);
                            for (int i = 0; i < 4; i++)
                            {
                                char h = hex[i];
                                bool ok = (h >= '0' && h <= '9') || (h >= 'a' && h <= 'f') || (h >= 'A' && h <= 'F');
                                if (!ok) throw new FormatException("Invalid unicode escape.");
                            }
                            _pos += 4;
                            sb.Append((char)Convert.ToUInt16(hex, 16));
                            break;
                        default:
                            throw new FormatException("Invalid escape character.");
                    }
                }
                else
                {
                    sb.Append(c);
                }
            }
            throw new FormatException("Unterminated JSON string.");
        }

        private object ReadNumber()
        {
            int start = _pos;
            bool isFloat = false;
            if (_text[_pos] == '-') _pos++;
            if (_pos >= _text.Length) throw new FormatException("Invalid number.");
            if (_text[_pos] == '0')
            {
                _pos++;
                if (_pos < _text.Length && _text[_pos] >= '0' && _text[_pos] <= '9')
                    throw new FormatException("Leading zeros are not allowed in JSON numbers.");
            }
            else if (_text[_pos] >= '1' && _text[_pos] <= '9')
            {
                while (_pos < _text.Length && _text[_pos] >= '0' && _text[_pos] <= '9') _pos++;
            }
            else throw new FormatException("Invalid number.");

            if (_pos < _text.Length && _text[_pos] == '.')
            {
                isFloat = true;
                _pos++;
                if (_pos >= _text.Length || _text[_pos] < '0' || _text[_pos] > '9')
                    throw new FormatException("Invalid fraction in number.");
                while (_pos < _text.Length && _text[_pos] >= '0' && _text[_pos] <= '9') _pos++;
            }
            if (_pos < _text.Length && (_text[_pos] == 'e' || _text[_pos] == 'E'))
            {
                isFloat = true;
                _pos++;
                if (_pos < _text.Length && (_text[_pos] == '+' || _text[_pos] == '-')) _pos++;
                if (_pos >= _text.Length || _text[_pos] < '0' || _text[_pos] > '9')
                    throw new FormatException("Invalid exponent in number.");
                while (_pos < _text.Length && _text[_pos] >= '0' && _text[_pos] <= '9') _pos++;
            }
            string raw = _text.Substring(start, _pos - start);
            if (!isFloat)
            {
                long l;
                if (long.TryParse(raw, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out l))
                    return l;
            }
            double d;
            if (double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out d) && !double.IsNaN(d) && !double.IsInfinity(d))
                return d;
            throw new FormatException("Number out of range.");
        }

        private void ExpectLiteral(string literal)
        {
            if (_pos + literal.Length > _text.Length || string.CompareOrdinal(_text, _pos, literal, 0, literal.Length) != 0)
                throw new FormatException("Invalid JSON literal.");
            _pos += literal.Length;
        }
    }
}
'@
}

function ConvertTo-StrictFileTime($Value) {
    # Legacy QWord reads can precede the first JSON parse in a new process.
    # Accept only integral values without referencing lazily compiled types.
    if ($Value -is [long] -or $Value -is [int]) {
        $ft = [long]$Value
        if ($ft -gt 0 -and $ft -le $DiskJanitorMaxFileTimeUtc) { return $ft }
    }
    return $null
}

function ConvertTo-StrictInt($Value, [int]$Min, [int]$Max) {
    if ($Value -is [int] -or $Value -is [long]) {
        $n = [long]$Value
        if ($n -ge $Min -and $n -le $Max) { return [int]$n }
    }
    return $null
}

function Get-JsonEntry($Obj, [string]$Name) {
    if ($Obj -is [DiskJanitor.StrictJsonObject]) {
        if ($Obj.Properties.ContainsKey($Name)) {
            return @{ Exists = $true; Value = $Obj.Properties[$Name] }
        }
        return @{ Exists = $false; Value = $null }
    }
    if ($Obj -is [Collections.IDictionary] -and ([Collections.IDictionary]$Obj).Contains($Name)) {
        return @{ Exists = $true; Value = $Obj[$Name] }
    }
    return @{ Exists = $false; Value = $null }
}

function Read-DiskJanitorFileTime($Key, [string]$Name) {
    try { $value = $Key.GetValue($Name, $null) } catch { return $null }
    $ft = ConvertTo-StrictFileTime $value
    if ($null -ne $ft) { [datetime]::FromFileTimeUtc($ft) }
}

function ConvertFrom-DiskJanitorScheduleStateJson([string]$Json) {
    if ([string]::IsNullOrWhiteSpace($Json)) { return @{ Valid = $false; Problem = 'The saved schedule state is empty.' } }
    Ensure-DiskJanitorStrictJson
    try {
        $raw = [DiskJanitor.StrictJson]::Parse($Json)
    } catch {
        return @{ Valid = $false; Problem = 'The saved schedule state is malformed.' }
    }
    if ($raw -isnot [DiskJanitor.StrictJsonObject]) {
        return @{ Valid = $false; Problem = 'The saved schedule state is malformed.' }
    }
    if ($raw.HasDuplicateKey) {
        return @{ Valid = $false; Problem = 'The saved schedule state contains duplicate properties.' }
    }

    $version = ConvertTo-StrictInt (Get-JsonEntry $raw 'version').Value 1 100
    if ($version -ne $DiskJanitorScheduleStateVersion) {
        return @{ Valid = $false; Problem = 'The saved schedule state version is unsupported.' }
    }

    $driveEntry = Get-JsonEntry $raw 'drive'
    $stateDrive = $null
    if ($driveEntry.Exists -and $null -ne $driveEntry.Value) {
        if ($driveEntry.Value -isnot [string] -or -not (Test-DiskJanitorDriveKey $driveEntry.Value)) {
            return @{ Valid = $false; Problem = 'The saved schedule drive key is invalid.' }
        }
        $stateDrive = $driveEntry.Value
    }

    $boundEntry = Get-JsonEntry $raw 'scheduleBound'
    if (-not $boundEntry.Exists -or $boundEntry.Value -isnot [bool]) { return @{ Valid = $false; Problem = 'The saved schedule state binding flag is invalid.' } }
    $bound = [bool]$boundEntry.Value

    $enabledEntry = Get-JsonEntry $raw 'enabled'
    if (-not $enabledEntry.Exists -or $enabledEntry.Value -isnot [bool]) { return @{ Valid = $false; Problem = 'The saved schedule state enabled flag is invalid.' } }
    $enabled = [bool]$enabledEntry.Value

    $minutes = ConvertTo-StrictInt (Get-JsonEntry $raw 'minutes').Value 1 1440
    if ($null -eq $minutes) { return @{ Valid = $false; Problem = 'The saved schedule state interval is out of range.' } }

    $genEntry = Get-JsonEntry $raw 'generation'
    if (-not $genEntry.Exists -or $genEntry.Value -isnot [string] -or [string]::IsNullOrWhiteSpace($genEntry.Value)) {
        return @{ Valid = $false; Problem = 'The saved schedule generation is missing.' }
    }
    $generation = [string]$genEntry.Value

    $anchorEntry = Get-JsonEntry $raw 'anchorFileTimeUtc'
    $anchorFt = $null
    if ($anchorEntry.Exists -and $null -ne $anchorEntry.Value) {
        $anchorFt = ConvertTo-StrictFileTime $anchorEntry.Value
        if ($null -eq $anchorFt) { return @{ Valid = $false; Problem = 'The saved schedule timing anchor is invalid.' } }
    }

    $successEntry = Get-JsonEntry $raw 'lastSuccessFileTimeUtc'
    $successFt = $null
    if ($successEntry.Exists -and $null -ne $successEntry.Value) {
        $successFt = ConvertTo-StrictFileTime $successEntry.Value
        if ($null -eq $successFt) { return @{ Valid = $false; Problem = 'The saved last-success timestamp is invalid.' } }
    }

    $lastOutcomeEntry = Get-JsonEntry $raw 'lastOutcome'
    $lastOutcome = $null
    if ($lastOutcomeEntry.Exists -and $null -ne $lastOutcomeEntry.Value) {
        if ($lastOutcomeEntry.Value -isnot [string]) { return @{ Valid = $false; Problem = 'The saved last outcome is invalid.' } }
        $lastOutcome = [string]$lastOutcomeEntry.Value
    }

    $lastOutAttEntry = Get-JsonEntry $raw 'lastOutcomeAttemptFileTimeUtc'
    $lastOutAttFt = $null
    if ($lastOutAttEntry.Exists -and $null -ne $lastOutAttEntry.Value) {
        $lastOutAttFt = ConvertTo-StrictFileTime $lastOutAttEntry.Value
        if ($null -eq $lastOutAttFt) { return @{ Valid = $false; Problem = 'The saved last outcome timestamp is invalid.' } }
    }

    $attempt = $null
    $attemptEntry = Get-JsonEntry $raw 'attempt'
    if ($attemptEntry.Exists -and $null -ne $attemptEntry.Value) {
        $attemptRaw = $attemptEntry.Value
        if ($attemptRaw -isnot [DiskJanitor.StrictJsonObject]) {
            return @{ Valid = $false; Problem = 'The saved attempt record is malformed.' }
        }
        if ($attemptRaw.HasDuplicateKey) {
            return @{ Valid = $false; Problem = 'The saved attempt record contains duplicate properties.' }
        }
        $aId = (Get-JsonEntry $attemptRaw 'id').Value
        $aDriveEntry = Get-JsonEntry $attemptRaw 'drive'
        $aDrive = $null
        if ($aDriveEntry.Exists -and $null -ne $aDriveEntry.Value) {
            if ($aDriveEntry.Value -isnot [string] -or -not (Test-DiskJanitorDriveKey $aDriveEntry.Value)) {
                return @{ Valid = $false; Problem = 'The saved attempt drive key is invalid.' }
            }
            $aDrive = [string]$aDriveEntry.Value
        }
        $aReason = (Get-JsonEntry $attemptRaw 'reason').Value
        $aStart = ConvertTo-StrictFileTime (Get-JsonEntry $attemptRaw 'startedFileTimeUtc').Value
        $aCompEntry = Get-JsonEntry $attemptRaw 'completedFileTimeUtc'
        $aComp = if (-not $aCompEntry.Exists -or $null -eq $aCompEntry.Value) { $null } else { ConvertTo-StrictFileTime $aCompEntry.Value }
        $aGen = (Get-JsonEntry $attemptRaw 'generation').Value
        $aSession = ConvertTo-StrictFileTime (Get-JsonEntry $attemptRaw 'sessionFileTimeUtc').Value
        $aState = (Get-JsonEntry $attemptRaw 'state').Value
        $aOrd = ConvertTo-StrictInt (Get-JsonEntry $attemptRaw 'retryOrdinal').Value 0 $DiskJanitorRetryMinutes.Count
        $aOutcomeEntry = Get-JsonEntry $attemptRaw 'outcome'
        $aOutcome = $aOutcomeEntry.Value
        $aReasonTextEntry = Get-JsonEntry $attemptRaw 'reasonText'
        $aReasonText = $aReasonTextEntry.Value
        $aRetryEligEntry = Get-JsonEntry $attemptRaw 'retryEligible'
        if ($aId -isnot [string] -or [string]::IsNullOrWhiteSpace($aId) -or
            $aReason -isnot [string] -or $aReason -cnotmatch '\A(?:Regular|Retry)\z' -or
            $null -eq $aStart -or
            ($aCompEntry.Exists -and $null -ne $aCompEntry.Value -and $null -eq $aComp) -or
            $aGen -isnot [string] -or [string]::IsNullOrWhiteSpace($aGen) -or
            $null -eq $aSession -or
            $aState -isnot [string] -or $aState -cnotmatch '\A(?:InProgress|Completed|Interrupted)\z' -or
            $null -eq $aOrd -or
            ($aOutcomeEntry.Exists -and $null -ne $aOutcome -and $aOutcome -isnot [string]) -or
            ($aReasonTextEntry.Exists -and $null -ne $aReasonText -and $aReasonText -isnot [string]) -or
            (-not $aRetryEligEntry.Exists -or $aRetryEligEntry.Value -isnot [bool])) {
            return @{ Valid = $false; Problem = 'The saved attempt record is malformed.' }
        }
        $attempt = [ordered]@{
            id                   = [string]$aId
            drive                = $aDrive
            reason               = [string]$aReason
            startedFileTimeUtc   = $aStart
            completedFileTimeUtc = $aComp
            generation           = [string]$aGen
            sessionFileTimeUtc   = $aSession
            state                = [string]$aState
            retryOrdinal         = $aOrd
            outcome              = $(if ($null -ne $aOutcome) { [string]$aOutcome } else { $null })
            reasonText           = $(if ($null -ne $aReasonText) { [string]$aReasonText } else { $null })
            retryEligible        = [bool]$aRetryEligEntry.Value
        }
    }

    $retry = $null
    $retryEntry = Get-JsonEntry $raw 'retry'
    if ($retryEntry.Exists -and $null -ne $retryEntry.Value) {
        $retryRaw = $retryEntry.Value
        if ($retryRaw -is [DiskJanitor.StrictJsonObject] -and (-not $retryRaw.HasDuplicateKey)) {
            $keysValid = $true
            foreach ($rk in $retryRaw.Properties.Keys) {
                if (-not $DiskJanitorRetryAllowedKeys.Contains($rk)) { $keysValid = $false; break }
            }
            if ($keysValid) {
                $rDue = ConvertTo-StrictFileTime (Get-JsonEntry $retryRaw 'dueFileTimeUtc').Value
                $rOrd = ConvertTo-StrictInt (Get-JsonEntry $retryRaw 'ordinal').Value 1 $DiskJanitorRetryMinutes.Count
                $rIssuing = (Get-JsonEntry $retryRaw 'issuingAttemptId').Value
                $rGen = (Get-JsonEntry $retryRaw 'generation').Value
                $rSession = ConvertTo-StrictFileTime (Get-JsonEntry $retryRaw 'sessionFileTimeUtc').Value
                $rDriveEntry = Get-JsonEntry $retryRaw 'drive'
                $rDrive = if ($rDriveEntry.Exists -and $rDriveEntry.Value -is [string] -and (Test-DiskJanitorDriveKey $rDriveEntry.Value)) { [string]$rDriveEntry.Value } else { $null }
                if ($null -ne $rDue -and $null -ne $rOrd -and
                    $rIssuing -is [string] -and -not [string]::IsNullOrWhiteSpace($rIssuing) -and
                    $rGen -is [string] -and -not [string]::IsNullOrWhiteSpace($rGen) -and
                    $null -ne $rSession -and
                    $null -ne $rDrive) {
                    $retry = [ordered]@{
                        dueFileTimeUtc     = $rDue
                        ordinal            = $rOrd
                        issuingAttemptId   = [string]$rIssuing
                        generation         = [string]$rGen
                        sessionFileTimeUtc = $rSession
                        drive              = $rDrive
                    }
                }
            }
        }
        # Malformed, duplicate-keyed, ambiguous or unattributed retry entries are rejected (treated as no retry) while keeping valid regular settings and history.
    }

    return @{
        Valid = $true
        Record = [ordered]@{
            version                       = $DiskJanitorScheduleStateVersion
            drive                         = $stateDrive
            scheduleBound                 = $bound
            enabled                       = $enabled
            minutes                       = $minutes
            generation                    = $generation
            anchorFileTimeUtc             = $anchorFt
            lastSuccessFileTimeUtc        = $successFt
            lastOutcome                   = $lastOutcome
            lastOutcomeAttemptFileTimeUtc = $lastOutAttFt
            attempt                       = $attempt
            retry                         = $retry
        }
    }
}

function ConvertTo-DiskJanitorScheduleStateJson($Record) {
    $json = $Record | ConvertTo-Json -Compress -Depth 6
    # A failed claim must leave the previous readable record intact.
    $check = ConvertFrom-DiskJanitorScheduleStateJson $json
    if (-not $check.Valid) { throw "Cannot persist an unreadable schedule record. $($check.Problem)" }
    return $json
}

function Read-DiskJanitorScheduleState($Key, [string]$Drive) {
    try { $raw = $Key.GetValue("${Drive}ScheduleState", $null) }
    catch { return @{ Present = $true; Valid = $false; Problem = 'The saved schedule state could not be read.' } }
    if ($null -eq $raw) { return @{ Present = $false; Valid = $true; Record = $null } }
    if ($raw -isnot [string]) { return @{ Present = $true; Valid = $false; Problem = 'The saved schedule state has the wrong type.' } }
    $parsed = ConvertFrom-DiskJanitorScheduleStateJson $raw
    $parsed.Present = $true
    return $parsed
}

function Get-DiskJanitorLegacyGeneration([string]$Drive, $Schedule) {
    $flag = if ($Schedule.Enabled) { '1' } else { '0' }
    "legacy:${Drive}:${flag}:$($Schedule.Minutes)"
}

function Read-DiskJanitorSchedule($Key, [string]$Drive) {
    # Only an explicitly saved, valid, consistent schedule grants permission. Missing means Off;
    # malformed, unreadable or inconsistent between Schedule and ScheduleState means Paused.
    try { $value = $Key.GetValue("${Drive}Schedule", $null) }
    catch {
        Write-Warning "$Drive automatic checks paused. The saved schedule could not be read."
        return @{ Enabled = $false; Minutes = 30; State = 'Paused'; Generation = $null; ScheduleState = $null; Problem = 'The saved schedule could not be read.' }
    }
    $stateInfo = Read-DiskJanitorScheduleState $Key $Drive
    if ($stateInfo.Present -and -not $stateInfo.Valid) {
        Write-Warning "$Drive automatic checks paused. $($stateInfo.Problem)"
        return @{ Enabled = $false; Minutes = 30; State = 'Paused'; Generation = $null; ScheduleState = $null; Problem = $stateInfo.Problem }
    }
    $record = $stateInfo.Record

    if ($null -eq $value) {
        if ($null -ne $record -and $record.scheduleBound) {
            Write-Warning "$Drive automatic checks paused. The saved schedule is missing while schedule state exists."
            return @{ Enabled = $false; Minutes = 30; State = 'Paused'; Generation = $null; ScheduleState = $record; Problem = 'The saved schedule is inconsistent.' }
        }
        return @{ Enabled = $false; Minutes = 30; State = 'Off'; Generation = $null; ScheduleState = $record; Problem = $null }
    }
    try {
        if ($value -isnot [string]) { throw 'The saved schedule has the wrong type.' }
        $schedule = ConvertFrom-DiskJanitorSchedule $value
    } catch {
        Write-Warning "$Drive automatic checks paused. $($_.Exception.Message)"
        return @{ Enabled = $false; Minutes = 30; State = 'Paused'; Generation = $null; ScheduleState = $record; Problem = $_.Exception.Message }
    }

    if ($null -ne $record -and $null -ne $record.drive -and -not [StringComparer]::Ordinal.Equals($record.drive, $Drive)) {
        if ($record.scheduleBound) {
            Write-Warning "$Drive automatic checks paused. The saved schedule state belongs to another drive."
            return @{ Enabled = $false; Minutes = 30; State = 'Paused'; Generation = $null; ScheduleState = $record; Problem = 'The saved schedule state belongs to another drive.' }
        }
        # Foreign unbound record (e.g. copied from another drive): ignore it so this drive keeps its own regular timing and zero foreign retries.
        $record = $null
    }

    if ($null -ne $record -and $record.scheduleBound) {
        if ($record.enabled -ne $schedule.Enabled -or $record.minutes -ne $schedule.Minutes) {
            Write-Warning "$Drive automatic checks paused. The saved schedule does not match its state record."
            return @{ Enabled = $false; Minutes = 30; State = 'Paused'; Generation = $null; ScheduleState = $record; Problem = 'The saved schedule is inconsistent with its state record.' }
        }
        $generation = $record.generation
    } else {
        $generation = Get-DiskJanitorLegacyGeneration $Drive $schedule
    }

    $schedule.State = if ($schedule.Enabled) { 'On' } else { 'Off' }
    $schedule.Generation = $generation
    $schedule.ScheduleState = $record
    $schedule.Problem = $null
    return $schedule
}

function Read-DiskJanitorScheduleLast($Key, [string]$Drive) {
    $last = Read-DiskJanitorFileTime $Key "${Drive}LastAutomaticCheck"
    return $last
}

# Matches an attempt to the active schedule for timing anchor and abandoned-run recovery.
# Also preserves timing evidence for upgraded pre-R2 (ace0bc7) unbound legacy records whose
# generation omitted the drive key ('legacy:<0|1>:<minutes>'), without authorizing retries.
function Test-DiskJanitorAttemptMatchesTiming($Record, $Schedule, [string]$Drive) {
    if ($null -eq $Record -or $null -eq $Record.attempt) { return $false }
    $attempt = $Record.attempt
    if ($null -ne $attempt.drive -and -not [StringComparer]::Ordinal.Equals($attempt.drive, $Drive)) { return $false }
    if ([StringComparer]::Ordinal.Equals($attempt.generation, $Schedule.Generation)) { return $true }
    if (-not $Record.scheduleBound -and $null -eq $Record.drive -and $null -eq $attempt.drive) {
        $flag = if ($Schedule.Enabled) { '1' } else { '0' }
        if ([StringComparer]::Ordinal.Equals($attempt.generation, "legacy:${flag}:$($Schedule.Minutes)")) { return $true }
    }
    return $false
}

# The attempt that last started under the active schedule generation and drive also anchors timing,
# so a crash mid-check or an upgrade from ace0bc7 never repeats early, while a newer schedule save sets its own fresh anchor.
function Get-DiskJanitorTimingAnchor($Key, [string]$Drive, $Schedule = $null) {
    $sched = if ($null -ne $Schedule) { $Schedule } else { Read-DiskJanitorSchedule $Key $Drive }
    $record = $sched.ScheduleState
    if ($null -ne $record) {
        $anchor = if ($null -ne $record.anchorFileTimeUtc) { [datetime]::FromFileTimeUtc($record.anchorFileTimeUtc) } else { $null }
        if (Test-DiskJanitorAttemptMatchesTiming $record $sched $Drive) {
            $attemptTime = [datetime]::FromFileTimeUtc($record.attempt.startedFileTimeUtc)
            if ($null -eq $anchor -or $attemptTime -gt $anchor) { $anchor = $attemptTime }
        }
        # Preserve a newer legacy LastAutomaticCheck only for unbound legacy records.
        if (-not $record.scheduleBound) {
            $legacyAnchor = Read-DiskJanitorScheduleLast $Key $Drive
            if ($legacyAnchor -and ($null -eq $anchor -or $legacyAnchor -gt $anchor)) { $anchor = $legacyAnchor }
        }
        return $anchor
    }
    $anchor = Read-DiskJanitorScheduleLast $Key $Drive
    $attempt = Read-DiskJanitorFileTime $Key "${Drive}LastAttempt"
    if ($attempt -and (-not $anchor -or $attempt -gt $anchor)) { return $attempt }
    return $anchor
}

# Returns the valid bound retry record only when it belongs to the target drive, the active enabled
# schedule generation, the verified current sign-in session, and a completed retry-eligible Failed
# issuing attempt with coherent timestamps, matching reason/ordinal, and exact representable deadline.
function Get-DiskJanitorValidRetry($SignIn, $Schedule, $Key, [string]$Drive) {
    if (-not $Schedule -or -not $Schedule.Enabled -or [string]::IsNullOrWhiteSpace($Schedule.Generation) -or -not (Test-DiskJanitorDriveKey $Drive)) { return $null }
    $signInUtc = ConvertTo-ValidUtcDateTime $SignIn
    if ($null -eq $signInUtc) { return $null }
    $record = $Schedule.ScheduleState
    if ($null -eq $record -or $null -eq $record.retry -or $null -eq $record.attempt) { return $null }
    if ($null -ne $record.drive -and -not [StringComparer]::Ordinal.Equals($record.drive, $Drive)) { return $null }
    $retry = $record.retry
    $attempt = $record.attempt
    $signInFt = $signInUtc.ToFileTimeUtc()

    # App 0.2.1 updates the legacy anchor on re-enable or an identical save
    # without changing the derived generation. Only unbound records use it.
    if (-not $record.scheduleBound) {
        $anchor = Get-DiskJanitorTimingAnchor $Key $Drive $Schedule
        if ($anchor -and $anchor.ToFileTimeUtc() -gt $attempt.startedFileTimeUtc) { return $null }
    }
    if (-not [StringComparer]::Ordinal.Equals($retry.drive, $Drive) -or -not [StringComparer]::Ordinal.Equals($attempt.drive, $Drive)) { return $null }
    if (-not [StringComparer]::Ordinal.Equals($retry.generation, $Schedule.Generation)) { return $null }
    if ($retry.sessionFileTimeUtc -ne $signInFt) { return $null }
    if (-not [StringComparer]::Ordinal.Equals($attempt.state, 'Completed') -or -not $attempt.retryEligible) { return $null }
    if (-not [StringComparer]::Ordinal.Equals($attempt.outcome, 'Failed')) { return $null }
    if ($null -eq $attempt.completedFileTimeUtc -or $attempt.completedFileTimeUtc -lt $attempt.startedFileTimeUtc) { return $null }
    if ($attempt.startedFileTimeUtc -lt $attempt.sessionFileTimeUtc) { return $null }
    if (-not [StringComparer]::Ordinal.Equals($attempt.id, $retry.issuingAttemptId)) { return $null }
    if (-not [StringComparer]::Ordinal.Equals($attempt.generation, $retry.generation)) { return $null }
    if ($attempt.sessionFileTimeUtc -ne $retry.sessionFileTimeUtc) { return $null }
    if ($attempt.retryOrdinal -eq 0 -and -not [StringComparer]::Ordinal.Equals($attempt.reason, 'Regular')) { return $null }
    if ($attempt.retryOrdinal -gt 0 -and -not [StringComparer]::Ordinal.Equals($attempt.reason, 'Retry')) { return $null }
    if ($retry.ordinal -ne ($attempt.retryOrdinal + 1)) { return $null }
    if ($retry.ordinal -lt 1 -or $retry.ordinal -gt $DiskJanitorRetryMinutes.Count) { return $null }
    $expectedDueUtc = Add-DiskJanitorMinutesSafe ([datetime]::FromFileTimeUtc($attempt.startedFileTimeUtc)) $DiskJanitorRetryMinutes[$retry.ordinal - 1]
    if ($null -eq $expectedDueUtc) { return $null }
    if ($retry.dueFileTimeUtc -ne $expectedDueUtc.ToFileTimeUtc()) { return $null }
    return $retry
}

# Regular or retry due. A retry requires matching drive, schedule generation, originating sign-in session,
# and a completed eligible issuing attempt. Unavailable sign-in evidence grants no permission.
function Get-DiskJanitorDispatchDecision($SignIn, [datetime]$Now, $Schedule, $Key, [string]$Drive) {
    $decision = @{ State = $Schedule.State; Reason = $null }
    if (-not $Schedule -or -not $Schedule.Enabled) { return $decision }
    $signInUtc = ConvertTo-ValidUtcDateTime $SignIn
    $nowUtc = ConvertTo-ValidUtcDateTime $Now
    if ($null -eq $signInUtc -or $null -eq $nowUtc) {
        $decision.State = 'Unavailable'
        return $decision
    }
    $anchor = Get-DiskJanitorTimingAnchor $Key $Drive $Schedule
    $regular = Get-DiskJanitorRegularDeadline $signInUtc $Schedule $anchor
    if ($null -eq $regular) {
        $decision.State = 'Unavailable'
        return $decision
    }
    if ($nowUtc -ge $regular) {
        $decision.Reason = 'Regular'
        return $decision
    }
    if ($nowUtc -lt $signInUtc) { return $decision }
    $retry = Get-DiskJanitorValidRetry $signInUtc $Schedule $Key $Drive
    if ($null -ne $retry) {
        $dueUtc = [datetime]::FromFileTimeUtc($retry.dueFileTimeUtc)
        if ($nowUtc -ge $dueUtc) { $decision.Reason = 'Retry' }
    }
    return $decision
}

function Get-DiskJanitorDispatchReason($SignIn, [datetime]$Now, $Schedule, $Key, [string]$Drive) {
    return (Get-DiskJanitorDispatchDecision $SignIn $Now $Schedule $Key $Drive).Reason
}

<#
Install and upgrade: records a missing System or Data schedule as off ('0:30'). Explicit values,
enabled or not and valid or not, are never changed; enrolled drives already default to off; and a
registered or enabled task grants nothing by itself. Returns the names that were written.
#>
function Initialize-DiskJanitorScheduleDefaults($Key) {
    $written = [Collections.Generic.List[string]]::new()
    foreach ($drive in 'System', 'Data') {
        $name = "${drive}Schedule"
        if ($null -eq $Key.GetValue($name, $null)) {
            $Key.SetValue($name, '0:30', [Microsoft.Win32.RegistryValueKind]::String)
            $written.Add($name)
        }
    }
    return ,$written
}

# Cheap pre-check without the sign-in time: could any drive have regular work, a bound due retry,
# or an abandoned in-progress attempt needing recovery? Never authorizes execution on its own.
function Test-DiskJanitorAnyPollWork($Key, [datetime]$Now, $Drives) {
    $nowUtc = ConvertTo-ValidUtcDateTime $Now
    if ($null -eq $nowUtc) { return $false }
    $nowFt = $nowUtc.ToFileTimeUtc()
    foreach ($drive in $Drives) {
        try {
            $schedule = Read-DiskJanitorSchedule $Key $drive
            $record = $schedule.ScheduleState
            if ($null -ne $record -and $null -ne $record.attempt -and [StringComparer]::Ordinal.Equals($record.attempt.state, 'InProgress') -and
                (Test-DiskJanitorAttemptMatchesTiming $record $schedule $drive)) { return $true }
            if (-not $schedule.Enabled) { continue }
            if (Test-DiskJanitorInterval $nowUtc $schedule (Get-DiskJanitorTimingAnchor $Key $drive $schedule)) { return $true }
            if ($null -ne $record -and $null -ne $record.retry -and $null -ne $record.attempt -and
                [StringComparer]::Ordinal.Equals($record.retry.drive, $drive) -and [StringComparer]::Ordinal.Equals($record.attempt.drive, $drive) -and
                [StringComparer]::Ordinal.Equals($record.retry.generation, $schedule.Generation) -and
                [StringComparer]::Ordinal.Equals($record.attempt.state, 'Completed') -and [StringComparer]::Ordinal.Equals($record.attempt.outcome, 'Failed') -and $record.attempt.retryEligible -and
                $nowFt -ge $record.retry.dueFileTimeUtc) {
                return $true
            }
        } catch { continue }
    }
    return $false
}

function Invoke-WithDiskJanitorLock([object]$Lock, [scriptblock]$Action) {
    if ($null -eq $Lock) { return (& $Action) }
    if ($Lock -is [Threading.Mutex]) {
        $acquired = $false
        try {
            try { $acquired = $Lock.WaitOne(5000) } catch [Threading.AbandonedMutexException] { $acquired = $true }
            if (-not $acquired) { throw [TimeoutException]::new('Timed out waiting for the DiskJanitor settings lock.') }
            return (& $Action)
        } finally {
            if ($acquired) { $Lock.ReleaseMutex() }
        }
    }
    $Lock.Enter()
    try { return (& $Action) } finally { $Lock.Exit() }
}

function Clear-DiskJanitorLegacyRetry($Key, [string]$Drive) {
    foreach ($name in "${Drive}NextRetry", "${Drive}RetryCount") {
        if ($null -ne $Key.GetValue($name, $null)) { $Key.DeleteValue($name, $false) }
    }
}

function Clear-DiskJanitorRetry($Key, [string]$Drive) {
    $stateInfo = Read-DiskJanitorScheduleState $Key $Drive
    if ($stateInfo.Present -and $stateInfo.Valid -and $null -ne $stateInfo.Record -and $null -ne $stateInfo.Record.retry) {
        $stateInfo.Record.retry = $null
        $Key.SetValue("${Drive}ScheduleState", (ConvertTo-DiskJanitorScheduleStateJson $stateInfo.Record), [Microsoft.Win32.RegistryValueKind]::String)
    }
    Clear-DiskJanitorLegacyRetry $Key $Drive
}

# A retry belongs to an enabled schedule only. Turning a drive off discards it, so turning it on again
# never inherits an old retry. Maintenance errors are isolated per drive so one failing drive never blocks others.
function Clear-DisabledDiskJanitorRetries($Key, $Drives, [scriptblock]$WriteLog = { param($Line) Write-DispatchLog $Line }) {
    foreach ($drive in $Drives) {
        try {
            if (-not (Read-DiskJanitorSchedule $Key $drive).Enabled) { Clear-DiskJanitorRetry $Key $drive }
        } catch {
            if ($null -ne $WriteLog) {
                & $WriteLog "${drive}: failed to clear disabled drive retry state ($($_.Exception.GetBaseException().Message))."
            }
        }
    }
}

# Explicit schedule save with a fresh per-drive generation, cleared retries, updated timing anchor,
# preserved legacy outcome history, and fail-closed write ordering under the short settings lock.
# Mirrors DiskJanitorScheduleStore.Save in .NET.
function Save-DiskJanitorSchedule($Key, [string]$Drive, [bool]$Enabled, [int]$Minutes, [datetime]$NowUtc = [datetime]::UtcNow,
        [object]$SettingsLock = $null, [string]$ExpectedGeneration = $null) {
    if ($Minutes -lt 1 -or $Minutes -gt 1440) {
        throw 'DiskJanitor check interval must be between 1 and 1,440 minutes.'
    }
    if (-not (Test-DiskJanitorDriveKey $Drive)) {
        throw 'Invalid DiskJanitor drive key.'
    }
    $now = ConvertTo-ValidUtcDateTime $NowUtc
    if ($null -eq $now) { throw 'A valid UTC timestamp is required to save a schedule.' }
    $serialized = "$(if ($Enabled) { 1 } else { 0 }):$Minutes"
    return (Invoke-WithDiskJanitorLock $SettingsLock {
        $current = Read-DiskJanitorSchedule $Key $Drive
        if (-not [string]::IsNullOrEmpty($ExpectedGeneration) -and -not [StringComparer]::Ordinal.Equals($current.Generation, $ExpectedGeneration)) {
            throw [InvalidOperationException]::new('The saved schedule changed concurrently. Reload and try again.')
        }
        $existing = $current.ScheduleState
        if ($null -ne $existing -and $null -ne $existing.drive -and -not [StringComparer]::Ordinal.Equals($existing.drive, $Drive)) {
            $existing = $null
        }
        $anchorFt = if ($Enabled) {
            $now.ToFileTimeUtc()
        } elseif ($null -ne $existing -and $null -ne $existing.anchorFileTimeUtc) {
            $existing.anchorFileTimeUtc
        } else {
            $legacyAnchor = Read-DiskJanitorScheduleLast $Key $Drive
            if ($legacyAnchor) { $legacyAnchor.ToFileTimeUtc() } else { $null }
        }
        $lastSuccessFt = if ($null -ne $existing -and $null -ne $existing.lastSuccessFileTimeUtc) {
            $existing.lastSuccessFileTimeUtc
        } else {
            $legacySuccess = Read-DiskJanitorFileTime $Key "${Drive}LastSuccessfulCheck"
            if ($legacySuccess) { $legacySuccess.ToFileTimeUtc() } else { $null }
        }
        $lastOutcome = if ($null -ne $existing -and $null -ne $existing.lastOutcome) {
            $existing.lastOutcome
        } else {
            $legacyOut = $Key.GetValue("${Drive}LastOutcome", $null)
            if ($legacyOut -is [string]) { Repair-DispatchOutcomeText $legacyOut } else { $null }
        }
        $lastOutcomeAttemptFt = if ($null -ne $existing -and $null -ne $existing.lastOutcomeAttemptFileTimeUtc) {
            $existing.lastOutcomeAttemptFileTimeUtc
        } elseif ($null -ne $existing -and $null -ne $existing.attempt -and -not [StringComparer]::Ordinal.Equals($existing.attempt.state, 'InProgress')) {
            $existing.attempt.startedFileTimeUtc
        } elseif ($null -eq $existing) {
            $legacyAttempt = Read-DiskJanitorFileTime $Key "${Drive}LastAttempt"
            if ($legacyAttempt) { $legacyAttempt.ToFileTimeUtc() } else { $null }
        } else {
            $null
        }
        $newGen = [guid]::NewGuid().ToString('N')
        $record = [ordered]@{
            version                       = $DiskJanitorScheduleStateVersion
            drive                         = $Drive
            scheduleBound                 = $true
            enabled                       = $Enabled
            minutes                       = $Minutes
            generation                    = $newGen
            anchorFileTimeUtc             = $anchorFt
            lastSuccessFileTimeUtc        = $lastSuccessFt
            lastOutcome                   = $lastOutcome
            lastOutcomeAttemptFileTimeUtc = $lastOutcomeAttemptFt
            attempt                       = if ($null -ne $existing) { $existing.attempt } else { $null }
            retry                         = $null
        }
        $json = ConvertTo-DiskJanitorScheduleStateJson $record
        if ($Enabled) {
            # Fail-closed order for enabling: state record first, then mirror anchor/clear retry, then Schedule last.
            $Key.SetValue("${Drive}ScheduleState", $json, [Microsoft.Win32.RegistryValueKind]::String)
            $Key.SetValue("${Drive}LastAutomaticCheck", $anchorFt, [Microsoft.Win32.RegistryValueKind]::QWord)
            Clear-DiskJanitorLegacyRetry $Key $Drive
            $Key.SetValue("${Drive}Schedule", $serialized, [Microsoft.Win32.RegistryValueKind]::String)
        } else {
            # Fail-closed order for disabling: Schedule off first so launcher immediately stops, then clear retries and save state.
            $Key.SetValue("${Drive}Schedule", $serialized, [Microsoft.Win32.RegistryValueKind]::String)
            Clear-DiskJanitorLegacyRetry $Key $Drive
            $Key.SetValue("${Drive}ScheduleState", $json, [Microsoft.Win32.RegistryValueKind]::String)
        }
        [pscustomobject]@{ Drive = $Drive; Enabled = $Enabled; Minutes = $Minutes; Generation = $newGen; AnchorUtc = $(if ($anchorFt) { [datetime]::FromFileTimeUtc($anchorFt) } else { $null }) }
    })
}

# Only a clearly known transient problem before any deletion or uncertain progress may be retried:
# TimeoutException, Win32Exception with a known transient Win32 code (32/33/170/258/1460), or an
# exact IOException carrying one of those FACILITY_WIN32 HRESULT codes. Unknown errors, permanent
# Win32 codes (e.g. 5 access denied, 87 invalid parameter), PathTooLongException, permissions,
# settings failures, and semantic wrappers default to ordinary cadence.
function Test-DiskJanitorTransient($Exception) {
    if ($null -eq $Exception) { return $false }
    $current = $Exception
    $depth = 0
    while ($null -ne $current -and $depth -lt 12) {
        $depth++
        if ($current -is [Management.Automation.RuntimeException] -or
            $current -is [Management.Automation.MethodInvocationException] -or
            $current -is [Reflection.TargetInvocationException]) {
            if ($null -eq $current.InnerException) { return $false }
            $current = $current.InnerException
            continue
        }
        if ($current -is [AggregateException]) {
            $flat = $current.Flatten()
            if ($flat.InnerExceptions.Count -ne 1) { return $false }
            $current = $flat.InnerExceptions[0]
            continue
        }
        break
    }
    if ($null -eq $current) { return $false }
    if ($current -is [TimeoutException]) { return $true }
    if ($current -is [ComponentModel.Win32Exception]) {
        return ($DiskJanitorTransientWin32Codes -contains [int]$current.NativeErrorCode)
    }
    if ($current.GetType() -eq [IO.IOException]) {
        $u = [BitConverter]::ToUInt32([BitConverter]::GetBytes([int]$current.HResult), 0)
        if (($u -band [uint32]4294901760) -eq [uint32]2147942400) {
            $win32 = [int]($u -band [uint32]65535)
            return ($DiskJanitorTransientWin32Codes -contains $win32)
        }
    }
    return $false
}

<#
Turns what one drive's check returned (or threw) into a typed outcome. Success is never inferred from
the absence of an exception: the engine must report a terminal outcome. Kind is Success, Deferred
(policy deferral, normal cadence), Retry (known transient failure before any deletion or uncertain progress) or Failure.
#>
function Get-DiskJanitorCheckOutcome($Result, $Exception, [int]$ExitCode) {
    $isDict = $Result -is [Collections.IDictionary]
    $deleted = $isDict -and $Result['deleted'] -eq $true
    $uncertain = $isDict -and (
        $Result['uncertain'] -eq $true -or
        $Result['outcome'] -ceq 'Partial' -or
        $Result['outcome'] -ceq 'Cleaned' -or
        (($Result['removedCount'] -is [int] -or $Result['removedCount'] -is [long]) -and $Result['removedCount'] -gt 0)
    )
    if ($Exception) {
        $retry = (-not $deleted) -and (-not $uncertain) -and (Test-DiskJanitorTransient $Exception)
        return @{ Outcome = 'Failed'; Kind = $(if ($retry) { 'Retry' } else { 'Failure' }); Deleted = $deleted
            Reason = $Exception.GetBaseException().Message }
    }
    if ($ExitCode) { return @{ Outcome = 'Failed'; Kind = 'Failure'; Deleted = $deleted; Reason = "The check exited with code $ExitCode." } }
    $outcome = if ($isDict) { [string]$Result['outcome'] } else { '' }
    $reason = if ($isDict) { [string]$Result['reason'] } else { '' }
    switch -CaseSensitive ($outcome) {
        'NoAction' { return @{ Outcome = 'NoAction'; Kind = 'Success'; Deleted = $deleted; Reason = $reason } }
        'Cleaned' { return @{ Outcome = 'Cleaned'; Kind = 'Success'; Deleted = $deleted; Reason = $reason } }
        'Deferred' { return @{ Outcome = 'Deferred'; Kind = 'Deferred'; Deleted = $deleted; Reason = $reason } }
        'Partial' { return @{ Outcome = 'Partial'; Kind = 'Failure'; Deleted = $deleted; Reason = $reason } }
        'Failed' { return @{ Outcome = 'Failed'; Kind = 'Failure'; Deleted = $deleted; Reason = $reason } }
        default { return @{ Outcome = 'Unknown'; Kind = 'Failure'; Deleted = $deleted; Reason = 'The check ended without reporting an outcome. It is not counted as successful.' } }
    }
}

# Repair only outgoing human-readable text. Never normalize authorization
# fields or JSON read from storage. A file name may contain an isolated surrogate.
function Repair-DispatchOutcomeText([string]$Text) {
    return [regex]::Replace($Text, '[\uD800-\uDBFF](?![\uDC00-\uDFFF])|(?<![\uD800-\uDBFF])[\uDC00-\uDFFF]', [string][char]0xfffd)
}

# Keeps reasons short and free of the profile path.
function Protect-DispatchText([string]$Text) {
    if (-not $Text) { return '' }
    $profile = [Environment]::GetFolderPath([Environment+SpecialFolder]::UserProfile)
    if ($profile) { $Text = $Text.Replace($profile, '%USERPROFILE%') }
    $Text = ($Text -replace '\s+', ' ').Trim()
    $Text = Repair-DispatchOutcomeText $Text
    if ($Text.Length -gt 300) {
        $elements = [Globalization.StringInfo]::GetTextElementEnumerator($Text)
        for ($i = 0; $i -lt 300; $i++) {
            if (-not $elements.MoveNext()) { return $Text }
        }
        if ($elements.MoveNext()) { return $Text.Substring(0, $elements.ElementIndex) + '...' }
    }
    return $Text
}

# Builds a coherent ScheduleState record from an existing record or legacy registry values.
function New-DiskJanitorWorkingRecord($Key, [string]$Drive, $Schedule) {
    if ($null -ne $Schedule.ScheduleState) {
        $src = $Schedule.ScheduleState
        $anchorFt = $src.anchorFileTimeUtc
        if (-not $src.scheduleBound) {
            $legacyAnchor = Read-DiskJanitorScheduleLast $Key $Drive
            if ($legacyAnchor -and ($null -eq $anchorFt -or $legacyAnchor.ToFileTimeUtc() -gt $anchorFt)) {
                $anchorFt = $legacyAnchor.ToFileTimeUtc()
            }
        }
        return [ordered]@{
            version                       = $DiskJanitorScheduleStateVersion
            drive                         = $Drive
            scheduleBound                 = [bool]$src.scheduleBound
            enabled                       = [bool]$Schedule.Enabled
            minutes                       = [int]$Schedule.Minutes
            generation                    = [string]$Schedule.Generation
            anchorFileTimeUtc             = $anchorFt
            lastSuccessFileTimeUtc        = $src.lastSuccessFileTimeUtc
            lastOutcome                   = $src.lastOutcome
            lastOutcomeAttemptFileTimeUtc = $src.lastOutcomeAttemptFileTimeUtc
            attempt                       = $src.attempt
            retry                         = $src.retry
        }
    }
    $legacyAnchor = Read-DiskJanitorScheduleLast $Key $Drive
    $legacyAttempt = Read-DiskJanitorFileTime $Key "${Drive}LastAttempt"
    $legacySuccess = Read-DiskJanitorFileTime $Key "${Drive}LastSuccessfulCheck"
    $legacyOutcome = $Key.GetValue("${Drive}LastOutcome", $null)
    return [ordered]@{
        version                       = $DiskJanitorScheduleStateVersion
        drive                         = $Drive
        scheduleBound                 = $false
        enabled                       = [bool]$Schedule.Enabled
        minutes                       = [int]$Schedule.Minutes
        generation                    = [string]$Schedule.Generation
        anchorFileTimeUtc             = $(if ($legacyAnchor) { $legacyAnchor.ToFileTimeUtc() } else { $null })
        lastSuccessFileTimeUtc        = $(if ($legacySuccess) { $legacySuccess.ToFileTimeUtc() } else { $null })
        lastOutcome                   = $(if ($legacyOutcome -is [string]) { Repair-DispatchOutcomeText $legacyOutcome } else { $null })
        lastOutcomeAttemptFileTimeUtc = $(if ($legacyAttempt) { $legacyAttempt.ToFileTimeUtc() } else { $null })
        attempt                       = $null
        retry                         = $null
    }
}

# An old app can reset the timer during a worker without replacing its InProgress
# record. Under both locks, retire only the superseded claim. Keep the previous
# terminal history and leave the newer legacy timer and settings untouched.
function Remove-SupersededLegacyClaim($Key, [string]$Drive, $Record) {
    if ($Record.scheduleBound -or -not [StringComparer]::Ordinal.Equals($Record.attempt.state, 'InProgress')) { return $false }
    $saved = Read-DiskJanitorScheduleLast $Key $Drive
    if (-not $saved -or $saved.ToFileTimeUtc() -le $Record.attempt.startedFileTimeUtc) { return $false }
    $Record.anchorFileTimeUtc = $saved.ToFileTimeUtc()
    $Record.attempt = $null
    $Record.retry = $null
    $Key.SetValue("${Drive}ScheduleState", (ConvertTo-DiskJanitorScheduleStateJson $Record), [Microsoft.Win32.RegistryValueKind]::String)
    return $true
}

# Recovers any abandoned InProgress attempt for a drive when the caller holds the execution lock
# (proving no live worker owns it). Records Interrupted without inventing removals or scheduling a retry.
function Repair-AbandonedDiskJanitorAttempt($Key, [string]$Drive, [datetime]$NowUtc, [scriptblock]$WriteLog) {
    $stateInfo = Read-DiskJanitorScheduleState $Key $Drive
    if (-not $stateInfo.Present -or -not $stateInfo.Valid -or $null -eq $stateInfo.Record) { return }
    $record = $stateInfo.Record
    if ($null -ne $record.drive -and -not [StringComparer]::Ordinal.Equals($record.drive, $Drive)) { return }
    if ($null -eq $record.attempt -or -not [StringComparer]::Ordinal.Equals($record.attempt.state, 'InProgress')) { return }
    # An abandoned InProgress attempt from a superseded schedule generation or foreign drive must never overwrite the newer schedule's state.
    if (-not [StringComparer]::Ordinal.Equals($record.attempt.generation, $record.generation)) { return }
    if ($null -ne $record.attempt.drive -and -not [StringComparer]::Ordinal.Equals($record.attempt.drive, $Drive)) { return }
    if (Remove-SupersededLegacyClaim $Key $Drive $record) { return }

    $interruptedReason = 'Previous scheduled check ended unexpectedly before completing. Progress is unknown; it will not retry early.'
    $outcomeText = "Interrupted: $interruptedReason"
    $completedFt = [Math]::Max($NowUtc.ToFileTimeUtc(), $record.attempt.startedFileTimeUtc)
    $record.drive = $Drive
    $record.attempt.drive = $Drive
    $record.attempt.state = 'Interrupted'
    $record.attempt.completedFileTimeUtc = $completedFt
    $record.attempt.outcome = 'Interrupted'
    $record.attempt.reasonText = $interruptedReason
    $record.attempt.retryEligible = $false
    $record.retry = $null
    $record.lastOutcome = $outcomeText
    $record.lastOutcomeAttemptFileTimeUtc = $record.attempt.startedFileTimeUtc
    if ($null -eq $record.anchorFileTimeUtc -or $record.attempt.startedFileTimeUtc -gt $record.anchorFileTimeUtc) {
        $record.anchorFileTimeUtc = $record.attempt.startedFileTimeUtc
    }
    $Key.SetValue("${Drive}ScheduleState", (ConvertTo-DiskJanitorScheduleStateJson $record), [Microsoft.Win32.RegistryValueKind]::String)
    Clear-DiskJanitorLegacyRetry $Key $Drive
    $Key.SetValue("${Drive}LastOutcome", $outcomeText, [Microsoft.Win32.RegistryValueKind]::String)
    $Key.SetValue("${Drive}LastAutomaticCheck", $record.anchorFileTimeUtc, [Microsoft.Win32.RegistryValueKind]::QWord)
    & $WriteLog "${Drive}: recovered abandoned attempt $($record.attempt.id) as Interrupted."
}

<#
One poll of the scheduled task. For each due drive:
1. Under the execution lock, any abandoned InProgress attempt from a crashed worker is recovered as Interrupted.
2. Under the short settings lock, permission and due reason are revalidated, any due retry is consumed,
   and an InProgress attempt bound to the current schedule generation and sign-in session is persisted BEFORE
   the worker runs. If persisting the claim fails, the worker is never invoked.
3. The settings lock is released while the worker executes so the UI never blocks on cleanup.
4. On completion, under the short settings lock, the claimed generation and attempt ID are verified before
   committing anchor, outcome, success or a bounded retry. A stale worker logs historical evidence and leaves
   the newer schedule untouched.
$Registry needs GetValue(name, default), SetValue(name, value, kind), DeleteValue(name, throw) and GetValueNames().
#>
# Parameter names are deliberately unusual: PowerShell names are case-insensitive, and a caller's
# script block such as { $signIn } must still find the caller's variable, not a parameter here.
function Invoke-DiskJanitorDispatch($Registry, [scriptblock]$UtcClock, [scriptblock]$SignInSource, [scriptblock]$RunDrive, [switch]$Quick,
        [scriptblock]$WriteLog = { param($Line) Write-DispatchLog $Line }, [object]$SettingsLock = $null, [object]$ExecutionLock = $null) {
    $execEntered = $false
    if ($null -ne $ExecutionLock) {
        if ($ExecutionLock -is [Threading.Mutex]) {
            try { $execEntered = $ExecutionLock.WaitOne(0) } catch [Threading.AbandonedMutexException] { $execEntered = $true }
        } else {
            $execEntered = [bool]$ExecutionLock.TryEnter()
        }
        if (-not $execEntered) {
            & $WriteLog 'Skipped this poll: another DiskJanitor session is running.'
            return @()
        }
    }
    try {
        $drives = Get-DiskJanitorDriveKeys $Registry
        Invoke-WithDiskJanitorLock $SettingsLock {
            Clear-DisabledDiskJanitorRetries $Registry $drives $WriteLog
        }
        $preNow = ConvertTo-ValidUtcDateTime (& $UtcClock)
        if ($null -eq $preNow) {
            & $WriteLog 'Skipped this poll: current UTC clock is unavailable.'
            return @()
        }
        if ($Quick -and -not (Test-DiskJanitorAnyPollWork $Registry $preNow $drives)) { return @() }

        $signInTime = $null
        try { $signInTime = ConvertTo-ValidUtcDateTime (& $SignInSource) } catch { $signInTime = $null }
        if ($null -eq $signInTime) {
            & $WriteLog 'Skipped this poll: Windows sign-in time is unavailable.'
            return @()
        }
        $signInFt = $signInTime.ToFileTimeUtc()

        $results = [Collections.Generic.List[object]]::new()
        foreach ($drive in $drives) {
            # Phase 1 (short settings lock): recover abandoned InProgress attempts, revalidate permission,
            # clear stale retries, and atomically claim the due attempt while consuming any retry BEFORE running the worker.
            $claim = $null
            try {
                $claim = Invoke-WithDiskJanitorLock $SettingsLock {
                    $claimTime = ConvertTo-ValidUtcDateTime (& $UtcClock)
                    if ($null -eq $claimTime) { return $null }
                    Repair-AbandonedDiskJanitorAttempt $Registry $drive $claimTime $WriteLog
                    $schedule = Read-DiskJanitorSchedule $Registry $drive
                    if (-not $schedule.Enabled) {
                        Clear-DiskJanitorRetry $Registry $drive
                        return $null
                    }
                    # Discard any retry from an earlier session or generation before checking eligibility.
                    if ($null -ne $schedule.ScheduleState -and $null -ne $schedule.ScheduleState.retry) {
                        $validRetry = Get-DiskJanitorValidRetry $signInTime $schedule $Registry $drive
                        if ($null -eq $validRetry) {
                            $schedule.ScheduleState.retry = $null
                            $Registry.SetValue("${drive}ScheduleState", (ConvertTo-DiskJanitorScheduleStateJson $schedule.ScheduleState), [Microsoft.Win32.RegistryValueKind]::String)
                            Clear-DiskJanitorLegacyRetry $Registry $drive
                        }
                    } elseif ($null -ne $Registry.GetValue("${drive}NextRetry", $null) -or $null -ne $Registry.GetValue("${drive}RetryCount", $null)) {
                        # Reject and remove unbound legacy retry values without touching valid regular settings.
                        Clear-DiskJanitorLegacyRetry $Registry $drive
                    }

                    $why = Get-DiskJanitorDispatchReason $signInTime $claimTime $schedule $Registry $drive
                    if (-not $why) { return $null }

                    $retryOrdinal = 0
                    if ($why -ceq 'Retry') {
                        $validRetry = Get-DiskJanitorValidRetry $signInTime $schedule $Registry $drive
                        if ($null -eq $validRetry) { return $null }
                        $retryOrdinal = [int]$validRetry.ordinal
                    }

                    $attemptId = [guid]::NewGuid().ToString('N')
                    $record = New-DiskJanitorWorkingRecord $Registry $drive $schedule
                    $record.drive = $drive
                    $record.attempt = [ordered]@{
                        id                   = $attemptId
                        drive                = $drive
                        reason               = $why
                        startedFileTimeUtc   = $claimTime.ToFileTimeUtc()
                        completedFileTimeUtc = $null
                        generation           = [string]$schedule.Generation
                        sessionFileTimeUtc   = $signInFt
                        state                = 'InProgress'
                        retryOrdinal         = $retryOrdinal
                        outcome              = $null
                        reasonText           = $null
                        retryEligible        = $false
                    }
                    # Consume any pending retry (whether dispatched as Retry or superseded by Regular) BEFORE invoking the worker.
                    $record.retry = $null
                    $Registry.SetValue("${drive}ScheduleState", (ConvertTo-DiskJanitorScheduleStateJson $record), [Microsoft.Win32.RegistryValueKind]::String)
                    Clear-DiskJanitorLegacyRetry $Registry $drive
                    $Registry.SetValue("${drive}LastAttempt", $claimTime.ToFileTimeUtc(), [Microsoft.Win32.RegistryValueKind]::QWord)
                    $Registry.SetValue("${drive}LastAttemptId", $attemptId, [Microsoft.Win32.RegistryValueKind]::String)

                    @{
                        AttemptId    = $attemptId
                        AttemptTime  = $claimTime
                        Why          = $why
                        Generation   = [string]$schedule.Generation
                        RetryOrdinal = $retryOrdinal
                        Minutes      = [int]$schedule.Minutes
                    }
                }
            } catch {
                # If the claim could not be safely persisted, never invoke the worker.
                & $WriteLog "${drive}: claim could not be persisted; skipped worker ($($_.Exception.GetBaseException().Message))."
                continue
            }
            if ($null -eq $claim) { continue }

            # Phase 2 (no settings lock held): run the drive check.
            $table = @{ outcome = $null; reason = $null; deleted = $false; uncertain = $false }
            $value = $null
            $failure = $null
            $global:LASTEXITCODE = 0
            try { $value = & $RunDrive $drive $table } catch { $failure = $_.Exception }
            $exitCode = [int]$global:LASTEXITCODE
            $returned = @($value | Where-Object { $_ -is [Collections.IDictionary] }) | Select-Object -Last 1
            if (-not $returned -or $table['deleted'] -or $table['uncertain'] -or $table['outcome']) {
                if ($returned) {
                    if ($null -ne $returned['outcome']) { $table['outcome'] = $returned['outcome'] }
                    if ($null -ne $returned['reason']) { $table['reason'] = $returned['reason'] }
                    if ($returned['deleted'] -eq $true) { $table['deleted'] = $true }
                    if ($returned['uncertain'] -eq $true) { $table['uncertain'] = $true }
                    if ($null -ne $returned['removedCount']) { $table['removedCount'] = $returned['removedCount'] }
                }
                $returned = $table
            }
            $check = Get-DiskJanitorCheckOutcome $returned $failure $exitCode
            $completed = ConvertTo-ValidUtcDateTime (& $UtcClock)
            if ($null -eq $completed -or $completed -lt $claim.AttemptTime) { $completed = $claim.AttemptTime }
            $reason = Protect-DispatchText $check.Reason
            $outcomeText = if ($reason) { "$($check.Outcome): $reason" } else { $check.Outcome }

            # Phase 3 (short settings lock): verify drive, generation and attempt ID before committing terminal state.
            $commit = $null
            try {
                $commit = Invoke-WithDiskJanitorLock $SettingsLock {
                $currentSchedule = Read-DiskJanitorSchedule $Registry $drive
                $currentStateInfo = Read-DiskJanitorScheduleState $Registry $drive
                $currentRecord = if ($currentStateInfo.Present -and $currentStateInfo.Valid) { $currentStateInfo.Record } else { $null }
                $sameGeneration = ($currentSchedule.State -ne 'Paused') -and ([StringComparer]::Ordinal.Equals($currentSchedule.Generation, $claim.Generation))
                $sameAttempt = ($null -ne $currentRecord -and $null -ne $currentRecord.attempt -and
                    [StringComparer]::Ordinal.Equals($currentRecord.attempt.id, $claim.AttemptId) -and
                    [StringComparer]::Ordinal.Equals($currentRecord.attempt.drive, $drive) -and
                    [StringComparer]::Ordinal.Equals($currentRecord.attempt.generation, $claim.Generation))
                if (-not $sameGeneration -or -not $sameAttempt) {
                    return @{ Stale = $true; RetryAt = $null }
                }
                if (Remove-SupersededLegacyClaim $Registry $drive $currentRecord) {
                    return @{ Stale = $true; RetryAt = $null }
                }

                $stillEnabled = [bool]$currentSchedule.Enabled
                $record = New-DiskJanitorWorkingRecord $Registry $drive $currentSchedule
                $record.drive = $drive
                $retryEligible = ([StringComparer]::Ordinal.Equals($check.Kind, 'Retry')) -and ([StringComparer]::Ordinal.Equals($check.Outcome, 'Failed')) -and (-not $check.Deleted) -and $stillEnabled
                $record.attempt = [ordered]@{
                    id                   = $claim.AttemptId
                    drive                = $drive
                    reason               = $claim.Why
                    startedFileTimeUtc   = $claim.AttemptTime.ToFileTimeUtc()
                    completedFileTimeUtc = $completed.ToFileTimeUtc()
                    generation           = $claim.Generation
                    sessionFileTimeUtc   = $signInFt
                    state                = 'Completed'
                    retryOrdinal         = $claim.RetryOrdinal
                    outcome              = $check.Outcome
                    reasonText           = $reason
                    retryEligible        = $retryEligible
                }
                $record.lastOutcome = $outcomeText
                $record.lastOutcomeAttemptFileTimeUtc = $claim.AttemptTime.ToFileTimeUtc()
                $retryAt = $null
                $writeSuccessFt = $null
                $writeAnchorFt = $null
                $writeRetryOrdinal = $null

                switch ($check.Kind) {
                    'Success' {
                        $record.lastSuccessFileTimeUtc = $completed.ToFileTimeUtc()
                        $record.anchorFileTimeUtc = $claim.AttemptTime.ToFileTimeUtc()
                        $record.retry = $null
                        $writeSuccessFt = $completed.ToFileTimeUtc()
                        $writeAnchorFt = $claim.AttemptTime.ToFileTimeUtc()
                    }
                    'Retry' {
                        $nextRetryUtc = if ($stillEnabled -and (-not $check.Deleted) -and $claim.RetryOrdinal -lt $DiskJanitorRetryMinutes.Count) {
                            Add-DiskJanitorMinutesSafe $claim.AttemptTime $DiskJanitorRetryMinutes[$claim.RetryOrdinal]
                        } else { $null }
                        if ($null -ne $nextRetryUtc) {
                            $retryAt = $nextRetryUtc
                            $nextOrdinal = $claim.RetryOrdinal + 1
                            $record.retry = [ordered]@{
                                dueFileTimeUtc     = $retryAt.ToFileTimeUtc()
                                ordinal            = $nextOrdinal
                                issuingAttemptId   = $claim.AttemptId
                                generation         = $claim.Generation
                                sessionFileTimeUtc = $signInFt
                                drive              = $drive
                            }
                            $writeRetryOrdinal = $nextOrdinal
                        } else {
                            $record.anchorFileTimeUtc = $claim.AttemptTime.ToFileTimeUtc()
                            $record.retry = $null
                            $writeAnchorFt = $claim.AttemptTime.ToFileTimeUtc()
                        }
                    }
                    default {
                        $record.anchorFileTimeUtc = $claim.AttemptTime.ToFileTimeUtc()
                        $record.retry = $null
                        $writeAnchorFt = $claim.AttemptTime.ToFileTimeUtc()
                    }
                }

                $Registry.SetValue("${drive}ScheduleState", (ConvertTo-DiskJanitorScheduleStateJson $record), [Microsoft.Win32.RegistryValueKind]::String)
                if ($null -ne $writeSuccessFt) {
                    $Registry.SetValue("${drive}LastSuccessfulCheck", $writeSuccessFt, [Microsoft.Win32.RegistryValueKind]::QWord)
                }
                if ($null -ne $writeAnchorFt) {
                    $Registry.SetValue("${drive}LastAutomaticCheck", $writeAnchorFt, [Microsoft.Win32.RegistryValueKind]::QWord)
                }
                if ($null -ne $retryAt) {
                    $Registry.SetValue("${drive}NextRetry", $retryAt.ToFileTimeUtc(), [Microsoft.Win32.RegistryValueKind]::QWord)
                    $Registry.SetValue("${drive}RetryCount", $writeRetryOrdinal, [Microsoft.Win32.RegistryValueKind]::DWord)
                } else {
                    Clear-DiskJanitorLegacyRetry $Registry $drive
                }
                $Registry.SetValue("${drive}LastOutcome", $outcomeText, [Microsoft.Win32.RegistryValueKind]::String)
                return @{ Stale = $false; RetryAt = $retryAt }
                }
            } catch {
                & $WriteLog "${drive}: failed to persist attempt $($claim.AttemptId) result ($($_.Exception.GetBaseException().Message))."
                continue
            }

            if ($commit.Stale) {
                & $WriteLog "${drive}: stale $($claim.Why) attempt $($claim.AttemptId) (generation $($claim.Generation)) finished after schedule changed: $outcomeText. Newer schedule preserved."
                $results.Add([pscustomobject]@{ Drive = $drive; AttemptId = $claim.AttemptId; AttemptUtc = $claim.AttemptTime; CompletedUtc = $completed
                    Outcome = $check.Outcome; Kind = $check.Kind; Reason = $reason; RetryEligible = $false; NextRetryUtc = $null; Stale = $true; Generation = $claim.Generation })
            } else {
                $retryAt = $commit.RetryAt
                $retryText = if ($retryAt) { " Retry at $($retryAt.ToLocalTime().ToString('yyyy-MM-dd HH:mm'))." } elseif ($check.Kind -eq 'Retry') { ' Retries exhausted; next regular check as scheduled.' } else { '' }
                & $WriteLog "${drive}: $($claim.Why) attempt $($claim.AttemptId) $outcomeText$retryText"
                $results.Add([pscustomobject]@{ Drive = $drive; AttemptId = $claim.AttemptId; AttemptUtc = $claim.AttemptTime; CompletedUtc = $completed
                    Outcome = $check.Outcome; Kind = $check.Kind; Reason = $reason; RetryEligible = ($check.Kind -eq 'Retry'); NextRetryUtc = $retryAt; Stale = $false; Generation = $claim.Generation })
            }
        }
        return ,$results
    } finally {
        if ($execEntered) {
            if ($ExecutionLock -is [Threading.Mutex]) { $ExecutionLock.ReleaseMutex() } else { $ExecutionLock.Exit() }
        }
    }
}

function Get-DiskJanitorDueDrives([datetime]$SignIn, [datetime]$Now, $System, $Data, $LastSystem, $LastData) {
    $systemDue = Test-DiskJanitorDue $SignIn $Now $System $LastSystem
    $dataDue = Test-DiskJanitorDue $SignIn $Now $Data $LastData
    if ($systemDue -and $dataDue) { return 'Both' }
    if ($systemDue) { return 'System' }
    if ($dataDue) { return 'Data' }
    return ''
}

# Read-only status snapshot using the exact same eligibility rules as dispatch without consuming retries.
function Get-DiskJanitorStatusSnapshot($Registry, $SignIn, [datetime]$Now) {
    $signInUtc = ConvertTo-ValidUtcDateTime $SignIn
    $nowUtc = ConvertTo-ValidUtcDateTime $Now
    $system = Read-DiskJanitorSchedule $Registry 'System'
    $data = Read-DiskJanitorSchedule $Registry 'Data'
    $due = ''
    if ($null -ne $signInUtc -and $null -ne $nowUtc) {
        $sysDecision = Get-DiskJanitorDispatchDecision $signInUtc $nowUtc $system $Registry 'System'
        $dataDecision = Get-DiskJanitorDispatchDecision $signInUtc $nowUtc $data $Registry 'Data'
        $system.State = $sysDecision.State
        $data.State = $dataDecision.State
        $sysDue = [bool]$sysDecision.Reason
        $dataDue = [bool]$dataDecision.Reason
        $due = if ($sysDue -and $dataDue) { 'Both' } elseif ($sysDue) { 'System' } elseif ($dataDue) { 'Data' } else { '' }
    }
    [pscustomobject]@{
        SignInUtc   = $signInUtc
        Unavailable = ($null -eq $signInUtc)
        System      = @{ Enabled = $system.Enabled; Minutes = $system.Minutes; State = $system.State }
        Data        = @{ Enabled = $data.Enabled; Minutes = $data.Minutes; State = $data.State }
        Due         = $due
    }
}

function Get-DiskJanitorSignIn {
    if (-not ('DiskJanitor.Session' -as [type])) {
        Add-Type -TypeDefinition @'
using System;
using System.ComponentModel;
using System.Runtime.InteropServices;

namespace DiskJanitor
{
    public static class Session
    {
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct WtsInfo
        {
            public int State;
            public uint SessionId, IncomingBytes, OutgoingBytes, IncomingFrames, OutgoingFrames;
            public uint IncomingCompressedBytes, OutgoingCompressedBytes;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Station;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 17)] public string Domain;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 21)] public string User;
            public long ConnectTime, DisconnectTime, LastInputTime, LogonTime, CurrentTime;
        }

        [DllImport("wtsapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool WTSQuerySessionInformation(IntPtr server, int session, int kind,
            out IntPtr buffer, out int bytes);
        [DllImport("wtsapi32.dll")]
        private static extern void WTSFreeMemory(IntPtr buffer);

        public static DateTime SignInUtc()
        {
            const int CurrentSession = -1;
            const int SessionInformation = 24;
            IntPtr buffer;
            int bytes;
            if (!WTSQuerySessionInformation(IntPtr.Zero, CurrentSession, SessionInformation, out buffer, out bytes))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            try
            {
                if (bytes < Marshal.SizeOf(typeof(WtsInfo)))
                    throw new InvalidOperationException("Windows returned incomplete session information.");
                var info = (WtsInfo)Marshal.PtrToStructure(buffer, typeof(WtsInfo));
                if (info.SessionId == 0 || info.LogonTime <= 0)
                    throw new InvalidOperationException("DiskJanitor needs an interactive Windows sign-in.");
                return DateTime.FromFileTimeUtc(info.LogonTime);
            }
            finally { WTSFreeMemory(buffer); }
        }
    }
}
'@
    }
    [DiskJanitor.Session]::SignInUtc()
}

# The task discards console output, so dispatch problems are written to logs\dispatcher.log
# (kept under 256 KiB). The engine's own history ignores this file.
function Write-DispatchLog([string]$Message) {
    try {
        $logs = if ($script:DispatchLogDirectory) { $script:DispatchLogDirectory } else { Join-Path $PSScriptRoot 'logs' }
        $item = Get-Item -LiteralPath $logs -Force -ErrorAction SilentlyContinue
        if ($item -and (-not $item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint))) { return }
        $null = [IO.Directory]::CreateDirectory($logs)
        $path = Join-Path $logs 'dispatcher.log'
        if ([IO.File]::Exists($path) -and (Get-Item -LiteralPath $path).Length -gt 256KB) { [IO.File]::Delete($path) }
        Add-Content -LiteralPath $path -Value ('[{0}] {1}' -f (Get-Date -Format 'yyyy-MM-dd HH:mm:ss zzz'), $Message) -Encoding UTF8
    } catch { }
}

if ($Dispatch -or $Status) {
    $ErrorActionPreference = 'Stop'
    $registry = [Microsoft.Win32.Registry]::CurrentUser.OpenSubKey('Software\StorageChronicle\DiskJanitor', [bool]$Dispatch)
    if (-not $registry) { throw 'DiskJanitor is not registered for this Windows user.' }
    $mutex = $null
    $settingsMutex = $null
    $entered = $false
    try {
        $sid = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
        $settingsMutex = [Threading.Mutex]::new($false, ('Global\DiskJanitor-Settings-' + $sid))
        $now = [datetime]::UtcNow
        if ($Status) {
            $signIn = $null
            try { $signIn = Get-DiskJanitorSignIn } catch { $signIn = $null }
            (Get-DiskJanitorStatusSnapshot $registry $signIn $now) | ConvertTo-Json -Compress
            return
        }
        $drives = Get-DiskJanitorDriveKeys $registry
        Invoke-WithDiskJanitorLock $settingsMutex { Clear-DisabledDiskJanitorRetries $registry $drives }
        if (-not (Test-DiskJanitorAnyPollWork $registry $now $drives)) { return }
        $signIn = $null
        try { $signIn = Get-DiskJanitorSignIn } catch { $signIn = $null }
        if ($null -eq $signIn) {
            Write-DispatchLog 'Skipped this poll: Windows sign-in time is unavailable.'
            return
        }

        $mutex = [Threading.Mutex]::new($false, ('Global\DiskJanitor-' + $sid))
        try { $entered = $mutex.WaitOne(0) } catch [Threading.AbandonedMutexException] { $entered = $true }
        if (-not $entered) { Write-DispatchLog 'Skipped this poll: another DiskJanitor session is running.'; return }
        $engine = Get-Item -LiteralPath (Join-Path $PSScriptRoot 'Invoke-DiskJanitor.ps1') -Force
        if ($engine.PSIsContainer -or ($engine.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw 'DiskJanitor requires a regular engine file.'
        }
        # Each drive's check fills its own result table; ordinary engine output is discarded and never
        # read as a result. Outcomes are written to the registry and logs\dispatcher.log per drive.
        $null = Invoke-DiskJanitorDispatch $registry { [datetime]::UtcNow } { $signIn } {
            param($Drive, $Result)
            $null = & $engine.FullName -Scheduled -ScheduledDrive $Drive -ScheduledResult $Result
        } -SettingsLock $settingsMutex
    } catch {
        if ($Dispatch) { Write-DispatchLog "Dispatch failed: $($_.Exception.Message) $($_.InvocationInfo.PositionMessage)" }
        throw
    } finally {
        if ($entered) { $mutex.ReleaseMutex() }
        if ($mutex) { $mutex.Dispose() }
        if ($settingsMutex) { $settingsMutex.Dispose() }
        $registry.Dispose()
    }
}
