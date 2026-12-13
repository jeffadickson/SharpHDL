"""Guard the generated artifacts and actual-output excerpts after regeneration."""
from pathlib import Path
import hashlib,json,re,zipfile,subprocess
r=Path(__file__).resolve().parents[1]
# Qualify versioned fixtures. Ignored outputs from other runs are disposable
# caches and must not change the result for the current source revision.
tracked=subprocess.check_output(['git','ls-files','-z','--','generated'],cwd=r).split(b'\0')
for name in tracked:
 if not name.endswith(b'.v'): continue
 path=r/name.decode('utf-8')
 if 'native' in path.relative_to(r/'generated').parts: continue
 assert not re.search(r'\bn_\d+\b',path.read_text()),f'Legacy temporary names: {path}'
for doc,rtl in [('HOW_THE_COMPILER_WORKS.md','generated/counter.v'),('examples/ThreeLanguages/README.md','generated/three-languages/AddTwo_CSharp.v')]:
 source=(r/doc).read_text(); output=(r/rtl).read_text()
 code=re.findall(r'```verilog\n(.*?)```',source,re.S)[0]
 for line in code.splitlines():
  assert line.strip() in output,f'{doc}: stale output line {line}'
source=(r/'HOW_THE_COMPILER_WORKS.md').read_text();output=(r/'generated/fsharp/FsFir.v').read_text()
code=re.findall(r'```verilog\n(.*?)```',source,re.S)[1]
for line in code.splitlines():assert line in output,f'Stale FIR excerpt: {line}'
manifest=json.loads((r/'generated/goboard/manifest.json').read_text())
for path,expected in manifest['sha256'].items():
 data=(r/path).read_bytes()
 # Source hashes were recorded from LF text. Git's Windows checkout conversion
 # must not invalidate them. Packed bitstreams retain exact binary-byte hashes.
 if Path(path).suffix in {'.cs','.v','.pcf'}: data=data.replace(b'\r\n',b'\n')
 assert hashlib.sha256(data).hexdigest()==expected,path
with zipfile.ZipFile(r/'docs/SharpHDL_Classroom_Proposal.docx') as z:
 text=z.read('word/document.xml').decode()
 assert 'Names on the wires' in text and 'n_effective_address' in text
 for title in ['Browser lab  Follow the clock','Browser lab  Guide and extension cards','Browser lab  Passing cards without losing one','Practice  Offer a card and give permission','Guided capstone  Count one shot per press']:
  assert title in text, title
 assert 'restore the constant to 2' in text
 rels=z.read('word/_rels/document.xml.rels').decode()
 for key in ['addtwo','counter','fsm','forloop','sequential','direct','skid']:
  assert 'SharpHDL_WASM_Lab.html#'+key in rels,key
print('PASS generated net names, actual Verilog excerpts, board hashes and workbook naming and WASM sections')
