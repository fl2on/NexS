"""Add verified aliases for resources already shipped with NexS. No source files are executed."""
from pathlib import Path, PurePosixPath
from concurrent.futures import ThreadPoolExecutor
import re, argparse, json, urllib.request, urllib.error, collections

def main():
    ap=argparse.ArgumentParser()
    ap.add_argument('source',type=Path)
    ap.add_argument('cdn',type=Path)
    ap.add_argument('output',type=Path)
    args=ap.parse_args()
    original=(args.cdn/'map.tsv').read_text(encoding='utf8').splitlines()
    entries=dict(line.split('\t') for line in original if line)
    known=set(entries.values())
    rules=json.loads((args.source/'rulesets/static/redirect/stable.json').read_text(encoding='utf8'))
    candidates={}
    for rule in rules:
        url=rule['condition'].get('urlFilter','')
        if not url.startswith('|https://') or not url.endswith('|'):continue
        url=url[9:-1]
        host,_,path=url.partition('/')
        if host not in {'code.jquery.com','ajax.aspnetcdn.com','cdnjs.cloudflare.com','ajax.googleapis.com','cdn.jsdelivr.net'}:continue
        if not re.search(r'\d+\.\d+\.\d+',path):continue
        if url in entries or not path.endswith(('.min.js','-min.js')):continue
        relative=rule['action']['redirect']['extensionPath'].removeprefix('/resources/')
        if relative not in known or '..' in PurePosixPath(relative).parts:continue
        file=args.cdn/relative
        if file.read_bytes()!=(args.source/'resources'/relative).read_bytes():continue
        candidates[url]=relative
    class NoRedirect(urllib.request.HTTPRedirectHandler):
        def redirect_request(self,*args):return None
    def check(item):
        url,rel=item
        expected=(args.cdn/rel).read_bytes()
        try:
            request=urllib.request.Request('https://'+url,headers={'Accept-Encoding':'identity'})
            with urllib.request.build_opener(urllib.request.ProxyHandler({}),NoRedirect).open(request,timeout=8) as response:
                if response.status==200 and not response.headers.get('X-Served-By','').startswith('NexS') and response.read(len(expected)+1)==expected:
                    return (url,rel)
        except (OSError,urllib.error.URLError):pass
        return None
    print('Candidates',len(candidates),flush=True)
    with ThreadPoolExecutor(4) as workers:
        extra=dict(pair for pair in workers.map(check,candidates.items()) if pair)
    print('Verified',len(extra),collections.Counter(k.split('/')[0] for k in extra))
    entries.update(extra)
    args.output.write_text(''.join(f'{k}\t{v}\n' for k,v in sorted(entries.items())),encoding='utf8',newline='\n')

if __name__=='__main__':main()
