"""Builds dist/cdn from a Decentraleyes checkout (MPL-2.0): the libraries big sites load from public
CDNs, served by NexS from this PC so the CDN never learns which page you are on.
Usage: python -I tools/cdn.py <decentraleyes folder> <dist folder>"""
import concurrent.futures, json, os, shutil, sys, urllib.request

HOSTS = {"ajax.googleapis.com", "cdnjs.cloudflare.com", "cdn.jsdelivr.net", "code.jquery.com", "ajax.aspnetcdn.com"}
src, dist = sys.argv[1], sys.argv[2]
out = os.path.join(dist, "cdn")
shutil.rmtree(out, ignore_errors=True)
os.makedirs(out)
rules = json.load(open(os.path.join(src, "rulesets", "static", "redirect", "stable.json"), encoding="utf-8"))
lines = []
for r in rules:
    url = r["condition"].get("urlFilter", "").strip("|")
    if not url.startswith("https://") or url.split("/")[2] not in HOSTS:
        continue  # regex rules and other CDNs are left to the network
    res = r["action"]["redirect"]["extensionPath"].lstrip("/")
    if url.rsplit("/", 1)[-1] + "m" != res.rsplit("/", 1)[-1]:
        continue  # a different file than asked (jquery.js -> jquery.min.js) would fail a page's integrity check
    target = os.path.join(out, *res.split("/")[1:])
    os.makedirs(os.path.dirname(target), exist_ok=True)
    if not os.path.exists(target):
        shutil.copyfile(os.path.join(src, *res.split("/")), target)
    lines.append(url[len("https://"):] + "\t" + "/".join(res.split("/")[1:]))
# Keep only files byte-identical to what the CDN serves today: a page that pins the file's hash
# (integrity="sha384-...") would refuse anything else.
def same(line):
    url, res = line.split("\t")
    try:
        req = urllib.request.Request("https://" + url, headers={"User-Agent": "Mozilla/5.0"})
        return urllib.request.urlopen(req, timeout=20).read() == open(os.path.join(out, *res.split("/")), "rb").read()
    except Exception:
        return False
with concurrent.futures.ThreadPoolExecutor(8) as pool:
    lines = [l for l, ok in zip(lines, pool.map(same, lines)) if ok]
kept = {l.split("\t")[1] for l in lines}
for root, _, files in os.walk(out):
    for f in files:
        rel = os.path.relpath(os.path.join(root, f), out).replace(os.sep, "/")
        if rel not in kept:
            os.remove(os.path.join(root, f))
open(os.path.join(out, "map.tsv"), "w", encoding="utf-8", newline="\n").write("\n".join(sorted(set(lines))) + "\n")
shutil.copyfile(os.path.join(src, "LICENSE.txt"), os.path.join(out, "LICENSE-Decentraleyes.txt"))
print(len(lines), "urls")
