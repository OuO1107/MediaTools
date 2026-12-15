param(
    [Parameter(Mandatory)][string]$FixtureRoot,
    [int]$Count = 100,
    [int]$Width = 1920,
    [int]$Height = 1080
)

$ErrorActionPreference = 'Stop'
$fixture = [IO.Path]::GetFullPath($FixtureRoot)
$testRoot = [IO.Path]::GetFullPath($env:MEDIATOOLS_TEST_ROOT)
if (-not $fixture.StartsWith($testRoot.TrimEnd('\') + '\', [StringComparison]::OrdinalIgnoreCase)) {
    throw 'FixtureRoot must stay inside MEDIATOOLS_TEST_ROOT.'
}
if (Test-Path -LiteralPath $fixture) { throw 'FixtureRoot already exists; refusing to overwrite fixture data.' }
$photos = Join-Path $fixture 'photos'
New-Item -ItemType Directory -Path $photos | Out-Null
$generator = @'
from PIL import Image, ImageDraw, ImageOps
import hashlib, json, os, sys
folder, count, width, height = sys.argv[1], int(sys.argv[2]), int(sys.argv[3]), int(sys.argv[4])
gray = Image.linear_gradient("L").resize((width, height))
image = ImageOps.colorize(gray, black=(24, 45, 92), white=(221, 199, 142)).convert("RGB")
gray.close()
draw = ImageDraw.Draw(image)
draw.ellipse((width // 3, height // 4, width * 2 // 3, height * 3 // 4), fill=(221, 67, 53))
logo = Image.new("RGBA", (320, 180), (0, 0, 0, 0))
ld = ImageDraw.Draw(logo)
ld.rounded_rectangle((10, 10, 309, 169), radius=24, fill=(32, 112, 244, 190))
ld.ellipse((64, 46, 255, 137), fill=(250, 210, 40, 210))
logo.save(os.path.join(os.path.dirname(folder), "logo.png"))
source = os.path.join(os.path.dirname(folder), "source.jpg")
exif = Image.Exif()
exif[271] = 'TestCamera'
image.save(source, "JPEG", quality=95, optimize=False, progressive=False, exif=exif)
image.close(); logo.close()
for index in range(count):
    path = os.path.join(folder, f"photo-{index:03}.jpg")
    with open(source, "rb") as original, open(path, "wb") as output:
        while block := original.read(1024 * 1024): output.write(block)
digest = hashlib.sha256(open(source, "rb").read()).hexdigest()
print(json.dumps({"count":count,"width":width,"height":height,"size_per_file":os.path.getsize(source),"sha256":digest}, indent=2))
'@
$script = Join-Path $fixture 'generate-fixture.py'
[IO.File]::WriteAllText($script, $generator, [Text.UTF8Encoding]::new($false))
python $script $photos $Count $Width $Height
if ($LASTEXITCODE -ne 0) { throw "Fixture generator exit=$LASTEXITCODE" }
