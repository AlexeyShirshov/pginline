"""Pin the source facts explaining why upstream initdb cannot be called unchanged
inside a single, already running backend lifetime. This is a source audit, not a
claim that the bootstrap entry point was ported or executed in the application.
"""
from pathlib import Path
import sys

source = Path(sys.argv[1])
initdb = (source / "src/bin/initdb/initdb.c").read_text()
main = (source / "src/backend/main/main.c").read_text()
bootstrap = (source / "src/backend/bootstrap/bootstrap.c").read_text()
start = initdb.index("initialize_data_directory(void)\n{")
end = initdb.index("\nint\nmain(", start)
sequence = initdb[start:end]
for required in ("test_config_settings();", "bootstrap_template1();", "PG_CMD_OPEN(cmd.data);",
                 "setup_auth(cmdfd);", "setup_schema(cmdfd);", "load_plpgsql(cmdfd);",
                 "make_template0(cmdfd);", "make_postgres(cmdfd);", "PG_CMD_CLOSE();"):
    if required not in sequence:
        raise SystemExit(f"Upstream bootstrap sequence changed: {required}")
for required in ("find_other_exec(", "popen(command, mode)", "system(cmd.data)"):
    if required not in initdb:
        raise SystemExit(f"Upstream initdb process dependency changed: {required}")
if 'strcmp(argv[1], "--boot")' not in main or "BootstrapModeMain(" not in main or "BootstrapModeMain(" not in bootstrap:
    raise SystemExit("Upstream native bootstrap entry point changed")
print("Upstream initdb uses separate executable probes, bootstrap backend and standalone catalog SQL phases.")
print("The supported runtime path instead copies the clean build-time catalog seed and re-identifies it in-process.")
print("PASS: bootstrap-source-audit")
