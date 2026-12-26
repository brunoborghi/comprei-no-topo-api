"""Frozen migration of the two known Firestore databases. No caller-selected production target."""

import argparse
from concurrent.futures import ThreadPoolExecutor
import json
import os
import pathlib
import sys
from urllib import request, parse, error

from authority import Blocked, POLICIES, TARGETS, canonical, execute, field, freeze, inspect_all, plan, validate


PROJECT = "manifest-camera-vlhpf"
NAMED = "ai-studio-compreinotopo-d38a7977-39d6-49f9-a2bb-429b57ab36c8"
ROOTS = {"api": ("comprei-no-topo-api","(default)"),"named": (PROJECT,NAMED)}
LOOPBACK = "http://127.0.0.1:18589/v1"


class NoRedirect(request.HTTPRedirectHandler):
    def redirect_request(self, *args):
        raise Blocked("Redirecionamento não permitido")


class Firestore:
    def __init__(self, production=False):
        self.production = production
        self.url = "https://firestore.googleapis.com/v1" if production else LOOPBACK
        self.token = os.environ.get("E05_MIGRATION_TOKEN") if production else "owner"
        if not self.token:
            raise Blocked("Falta a identidade de migração")
        self.http = request.build_opener(NoRedirect)
        self.roots={}
        for side,(project,db) in ROOTS.items():
            if not production:
                project,db="demo-e05-"+side,"(default)"
            self.roots[side]=f"projects/{project}/databases/{db}/documents"
        self.times={}

    def send(self,url,body=None):
        req = request.Request(url,data=canonical(body) if body is not None else None,
                              headers={"Authorization":"Bearer "+self.token,"Content-Type":"application/json"})
        if self.production and url.startswith("https://identitytoolkit.googleapis.com/"):
            req.add_header("x-goog-user-project",PROJECT)
        with self.http.open(req,timeout=40) as response:
            return json.load(response)

    def aligned(self,data):
        users=[]
        for key,row in data["api"].items():
            if not key.endswith("/consolidated/revision"): continue
            root=key.removesuffix("revision")
            paths=[root+"summary"]
            summary=data["api"].get(paths[0],{})
            if summary.get("separateReturns",{}).get("booleanValue"):
                paths.append(root+"returns")
            if "revision" in row and all(self.times.get(("api",p))==self.times[("api",key)]
                                    and data["api"].get(p,{}).get("projectionRevision")==row["revision"]
                                    for p in paths):
                users.append(root.removesuffix("/consolidated/"))
        return users

    def verified(self,data):
        uids=sorted({path.split("/")[1] for entries in data.values() for path in entries})
        if not self.production:
            return [uid for uid in uids if uid.startswith("demo-")]
        known=[]
        for start in range(0,len(uids),50):
            ids=uids[start:start+50]
            response=self.send(f"https://identitytoolkit.googleapis.com/v1/projects/{PROJECT}/accounts:lookup"
                               "?fields=users(localId,disabled,emailVerified)",{"localId":ids})
            known.extend(user["localId"] for user in response.get("users",[])
                         if user.get("emailVerified") and not user.get("disabled") and user["localId"] in ids)
        return sorted(set(known))

    def snapshot(self):
        self.times={}
        def one_side(side):
            root=self.roots[side]
            def pages(path,listing):
                suffix="" if listing else ":listCollectionIds"
                url=self.url+"/"+root+"/"+parse.quote(path,safe="/")+suffix
                opts={"pageSize":200}
                if listing: opts["showMissing"]="true"
                for _ in range(10000):
                    r=self.send(url+"?"+parse.urlencode(opts)) if listing else self.send(url,opts)
                    yield r
                    if not r.get("nextPageToken"): return
                    opts["pageToken"]=r["nextPageToken"]
                raise Blocked("Paginação sem fim")
            def listing(path):
                for response in pages(path,True):
                    for item in response.get("documents",[]):
                        relative=item["name"].removeprefix(root+"/")
                        if relative==item["name"]: raise Blocked("Banco divergente")
                        # Some emulator versions include the deletion timestamp on a missing
                        # parent. Resolve empty rows by exact get without inventing a profile.
                        if "updateTime" in item and not item.get("fields"):
                            try:
                                item=self.send(self.url+"/"+root+"/"+parse.quote(relative,safe="/"))
                            except error.HTTPError as problem:
                                if problem.code != 404: raise
                                item={}
                        if "updateTime" in item:
                            self.times[(side,relative)]=item["updateTime"]
                            yield relative,item.get("fields",{})
                        else:
                            yield relative,None
            def children(path):
                for response in pages(path,False):
                    yield from response.get("collectionIds",[])
            # Only listCollectionIds runs concurrently. Never parallelize the commits.
            with ThreadPoolExecutor(max_workers=6) as readers:
                return inspect_all(listing,children,readers.map)
        return {side:one_side(side) for side in self.roots}

    def commit(self,op):
        side=op["side"]
        root=self.roots[side]
        writes=[]
        for path,fields in op["after"].items():
            name=root+"/"+path
            stamp=self.times.get((side,path))
            if "mask" in op:
                mask = op["mask"]
                parts = path.split("/")
                if (side != "named" or len(parts) != 2 or parts[0] != "users" or not stamp or
                        not mask or set(mask) - TARGETS or fields is None or fields.get("ownerId") != field(parts[1])):
                    raise Blocked("Alteração de metas inválida")
                writes.append({"update": {"name": name, "fields": {k: fields[k] for k in mask if k in fields}},
                               "updateMask": {"fieldPaths": mask}, "currentDocument": {"updateTime": stamp}})
                continue
            if fields is None and not stamp:
                raise Blocked("Documento de reversão ausente")
            pre={"updateTime":stamp} if stamp else {"exists":False}
            action={"delete":name} if fields is None else {"update":{"name":name,"fields":fields}}
            writes.append({**action,"currentDocument":pre})
        if len(writes)>400 or len(canonical(writes))>9_000_000:
            raise Blocked("Lote excede o limite")
        response=self.send(self.url+"/"+root+":commit",{"writes":writes})
        if len(response.get("writeResults",[]))!=len(writes):
            raise Blocked("Confirmação incompleta")


def save(path,payload):
    if path.is_symlink() or not path.parent.is_dir():
        raise Blocked("Diretório inválido")
    if os.name!="nt" and path.parent.stat().st_mode & 0o077:
        raise Blocked("Diretório deve ser privado")
    if pathlib.Path(__file__).resolve().parents[2] in path.resolve().parents:
        raise Blocked("Evidências privadas devem ficar fora do projeto")
    with os.fdopen(os.open(path,os.O_WRONLY|os.O_CREAT|os.O_EXCL,0o600),"wb") as out:
        out.write(canonical(payload))
        out.flush()
        os.fsync(out.fileno())


def main():
    cli=argparse.ArgumentParser()
    cli.add_argument("mode",choices=["inventory","verify","apply","reverse"])
    cli.add_argument("file",type=pathlib.Path)
    cli.add_argument("--production",action="store_true")
    cli.add_argument("--frozen",action="store_true")
    cli.add_argument("--confirm")
    cli.add_argument("--policy", choices=POLICIES)
    args=cli.parse_args()
    if args.mode == "inventory" and args.production and args.policy is None:
        cli.error("Escolha explicitamente --policy para inventariar produção")
    if args.mode != "inventory" and args.policy is not None:
        cli.error("A política é definida no inventário")
    db=Firestore(args.production)
    if args.mode=="inventory":
        data=db.snapshot()
        proposal=plan(data,db.verified(data),aligned=db.aligned(data),policy=args.policy or "merge")
        record={"roots":db.roots,"plan":proposal}
        save(args.file,record)
        print(json.dumps({"digest":freeze(record),"policy":proposal["policy"],"documents":len(proposal["manifest"]),
                          "issues":len(proposal["blocked"]),"batches":len(proposal["ops"])}))
        return 2 if proposal["blocked"] else 0
    record=json.loads(args.file.read_bytes())
    if freeze(record)!=args.confirm or record["roots"]!=db.roots:
        raise Blocked("Ambiente ou manifesto divergente")
    proposal=record["plan"]
    validate(proposal)
    if (args.mode == "verify" or proposal.get("policy") != "archive-legacy") and db.verified(proposal["source"])!=proposal["verified"]:
        raise Blocked("Titular ou conflito pendente")
    if args.mode=="verify":
        from authority import destination
        if freeze(db.snapshot())!=freeze(destination(proposal)):
            raise Blocked("Conteúdo final divergente")
    else:
        if not args.frozen:
            raise Blocked("Confirme a contenção e a drenagem de todos os escritores")
        execute(db,proposal,reverse=args.mode=="reverse")
    print("Estado conferido")
    return 0


if __name__=="__main__":
    try:
        sys.exit(main())
    except error.HTTPError as failure:
        sys.exit(f"HTTP {failure.code}. Verificar o estado antes de retomar.")
    except Blocked as failure:
        sys.exit(str(failure))
    except Exception as failure:
        sys.exit(type(failure).__name__+". Conferir o manifesto protegido.")
