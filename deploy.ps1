exit

dotnet @(
    "run"
    "--project"
    ".\ContentPackageBuilder\ContentPackageBuilder.csproj"
    "--platforms"
    "Windows"
    "--targets"
    "Client"
    "--configuration"
    "Release"
    "--include-bin"
    "--yes"
)
