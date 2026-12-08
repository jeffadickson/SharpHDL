from pathlib import Path
import subprocess, sys

root = Path(__file__).resolve().parents[2]
sdkroot = Path(sys.argv[1]).resolve()
dotnet = sdkroot / "dotnet"
out_dir = root / "build/tinyrisc"
out_dir.mkdir(parents=True, exist_ok=True)
proj = root / "examples/TinyRisc/TinyRisc.csproj"
subprocess.run(
    [str(dotnet), "build", str(proj), "-c", "Release", "-o", str(out_dir), "--nologo"],
    check=True,
)
