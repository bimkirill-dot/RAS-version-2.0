# -*- coding: utf-8 -*-
"""Клиент моста Claude Code ↔ Revit (tools\\RevitDev, расширение pyRevit RASDev.extension).

  python tools/RevitDev/revit.py status
  python tools/RevitDev/revit.py exec <файл.py> [args-json]
  python tools/RevitDev/revit.py code "<код>"
  python tools/RevitDev/revit.py restore "<отбор листов>" [--keep] [--no-shots] [--bin <файл>]
"""
import json
import os
import sys
import urllib.request

PORT = int(os.environ.get("RAS_DEV_PORT", "48890"))
BASE = f"http://127.0.0.1:{PORT}"
HERE = os.path.dirname(os.path.abspath(__file__))


def token():
    path = os.path.join(os.environ["LOCALAPPDATA"], "RAS_v_2.0", "dev", "token.txt")
    with open(path, encoding="utf-8") as f:
        return f.read().strip()


def call(method, route, body=None, timeout=4 * 3600):
    data = json.dumps(body).encode("utf-8") if body is not None else None
    req = urllib.request.Request(BASE + route, data=data, method=method, headers={"Content-Type": "application/json"})
    try:
        with urllib.request.urlopen(req, timeout=timeout) as r:
            return json.loads(r.read().decode("utf-8"))
    except urllib.error.HTTPError as e:
        return {"ok": False, "http": e.code, "body": e.read().decode("utf-8", "replace")}


def show(res):
    if isinstance(res, dict) and "output" in res:
        out = res.pop("output") or ""
        print(json.dumps(res, ensure_ascii=False, indent=1))
        if out:
            print(out)
    else:
        print(json.dumps(res, ensure_ascii=False, indent=1))


def main(argv):
    if not argv:
        print(__doc__)
        return 2
    cmd = argv[0]
    if cmd == "status":
        show(call("GET", "/status"))
    elif cmd == "exec":
        args = json.loads(argv[2]) if len(argv) > 2 else {}
        show(call("POST", "/exec", {"token": token(), "file": os.path.abspath(argv[1]), "args": args}))
    elif cmd == "code":
        show(call("POST", "/exec", {"token": token(), "code": argv[1]}))
    elif cmd == "restore":
        args = {"sheets": argv[1], "keep": "--keep" in argv, "shots": "--no-shots" not in argv}
        # «14-41» — листы с номерами от 14 до 41
        # «23,29,31» — листы с этими номерами
        if "," in argv[1] and all(x.strip().isdigit() for x in argv[1].split(",")):
            args = {"sheets": "", "numbers": [x.strip() for x in argv[1].split(",")], "keep": args["keep"], "shots": args["shots"]}
        elif "-" in argv[1] and all(x.strip().isdigit() for x in argv[1].split("-", 1)):
            a, b = (int(x) for x in argv[1].split("-", 1))
            args = {"sheets": "", "numbers": [str(n) for n in range(a, b + 1)], "keep": args["keep"], "shots": args["shots"]}
        if "--bin" in argv:
            args["bin"] = argv[argv.index("--bin") + 1]
        show(call("POST", "/exec", {"token": token(), "file": os.path.join(HERE, "restore.py"), "args": args}))
        # копия сборки модуля моста выгружается только сборкой мусора — сразу, иначе окно «Отразить блок» у плагина не
        # открывается, пока копия жива (01.12.2026)
        call("POST", "/exec", {"token": token(), "code": "from System import GC\nfor _ in range(3):\n    GC.Collect()\n    GC.WaitForPendingFinalizers()\n"})
    else:
        print(__doc__)
        return 2
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
