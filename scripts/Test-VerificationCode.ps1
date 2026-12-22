$ErrorActionPreference = 'Stop'
# Run in a fresh pwsh process. Add-Type has no regex source generator.
$source = Get-Content -Raw "$PSScriptRoot/../src/Wino.Core.Domain/Misc/VerificationCodeExtractor.cs"
$source = [regex]::Replace($source, '(?s)\[GeneratedRegex\((.*?)\)\]\s+private static partial Regex (\w+)\(\);', 'private static readonly Regex $2Instance = new Regex($1); private static Regex $2() => $2Instance;')
Add-Type -TypeDefinition $source
function Assert-Code($body, $expected, $subject = '') {
    $actual = [Wino.Core.Domain.Misc.VerificationCodeExtractor]::FromHeader($subject, $body)
    if ($actual -cne $expected) { throw "Expected [$expected], got [$actual] for [$body]" }
}
Assert-Code 'Please use the verification code below to verify that the email address belongs to you. Verification code: 123400' '123400'
foreach ($distance in 70..79) {
    $gap = ' ' * $distance
    foreach ($token in '012340', '٨٧٦٥٤٠', '123 450', 'A2B3C0', '0 1 2 3 4 0') {
        $expected = switch ($token) {
            '٨٧٦٥٤٠' { '876540' }
            default { $token.Replace(' ', '') }
        }
        Assert-Code "code$gap$token" $expected
        Assert-Code "$token${gap}verification" $expected
        Assert-Code "$gap$token" $expected 'Verification code'
    }
    Assert-Code "code${gap}123456789" $null
    Assert-Code "123456789${gap}code" $null
}
Assert-Code ('code' + (' ' * 80) + '123456') $null
Assert-Code 'رمز التحقق ١٢٣٤٥٠' '123450'
Assert-Code 'OTP 123456 10 minutes' '123456'
Assert-Code 'Order 123456' $null
'Verification code checks passed'
