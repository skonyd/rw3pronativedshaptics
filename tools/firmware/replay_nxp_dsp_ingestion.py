"""Count real legacy one-slot tap/DSP losses without changing guest output."""
import argparse
from pathlib import Path
import hashlib
import json
from unicorn import UC_HOOK_CODE, UC_HOOK_MEM_WRITE
from unicorn.arm_const import UC_ARM_REG_R1, UC_ARM_REG_R2, UC_ARM_REG_R3
import replay_nxp_foreground_time as f
from nxp_usb_audio_out import word
from simulate_audio_haptics import TAP, TAP_BUFFER, TAP_READY, WORKER, DSP, ZERO, STOCK_SHA256, verify

instances=[]
class Audit(f.ForegroundLab):
 def __init__(self,*a,**kw):
  super().__init__(*a,**kw);instances.append(self)
  self.taps=[];self.copies=[];self.processed=[];self.pending=None;self.processing=None
  self.cpu.hook_add(UC_HOOK_CODE,self.entry,begin=TAP,end=TAP)
  self.cpu.hook_add(UC_HOOK_CODE,self.worker,begin=WORKER,end=WORKER)
  self.cpu.hook_add(UC_HOOK_CODE,self.step,begin=DSP,end=DSP)
  self.cpu.hook_add(UC_HOOK_MEM_WRITE,self.ready,begin=TAP_READY,end=TAP_READY+3)
 def repeat(self):
  irq=self.irq;return irq.context_restart or (irq.servicing and irq.preempt is not None) or (not irq.servicing and irq.foreground_irq)
 def entry(self,cpu,pc,size,data):
  if self.repeat():return
  source=cpu.reg_read(UC_ARM_REG_R2);n=cpu.reg_read(UC_ARM_REG_R3)
  self.taps.append({'cycle':self.timer.cycles,'source':source,'bytes':n,'busy':word(cpu,TAP_READY),'enabled':word(cpu,TAP_READY-4),'hash':hashlib.sha256(cpu.mem_read(source,n)).hexdigest()})
 def worker(self,cpu,pc,size,data):
  if self.repeat():return
  if word(cpu,TAP_READY):self.processing=self.pending
 def step(self,cpu,pc,size,data):
  if self.repeat() or self.processing is None:return
  if cpu.reg_read(UC_ARM_REG_R1)!=TAP_BUFFER:return
  t=self.taps[self.processing]
  verify(hashlib.sha256(cpu.mem_read(TAP_BUFFER,192)).hexdigest()==t['hash'],'DSP input changed')
  self.processed.append(self.processing)
 def ready(self,cpu,access,address,size,value,data):
  verify(size==4 and value in (0,1),'Unexpected mailbox write')
  if value:
   verify(self.pending is None and self.taps[-1]['busy']==0,'Busy mailbox overwritten')
   self.pending=len(self.taps)-1;self.copies.append(self.pending)
  else:
   verify(self.pending is not None and self.processing==self.pending and self.processed[-1]==self.pending,'Unprocessed mailbox discarded')
   self.pending=self.processing=None

def main():
 parser=argparse.ArgumentParser(description=__doc__)
 parser.add_argument('stock',type=Path);parser.add_argument('dsp',type=Path);parser.add_argument('reference',type=Path)
 args=parser.parse_args();image=args.stock.read_bytes();binary=args.dsp.read_bytes()
 baseline=json.loads(args.reference.read_text(encoding='utf-8'))
 verify(hashlib.sha256(image).hexdigest()==STOCK_SHA256,'Unexpected stock image')
 verify(hashlib.sha256(binary).hexdigest()==baseline['input_sha256']['dsp'],'Legacy audit requires the pinned legacy DSP')
 reference=baseline['foreground_time']['scenes']['stereo']
 old=f.ForegroundLab;f.ForegroundLab=Audit
 try:result,_,_=f.scene(image,binary)
 finally:f.ForegroundLab=old
 lab=instances[-1]
 source=[i for i,t in enumerate(lab.taps) if t['source']!=ZERO]
 processed=[i for i in lab.processed if lab.taps[i]['source']!=ZERO]
 skipped=[i for i in source if i not in processed]
 verify(result==reference,'Observation changed the published canonical result')
 verify(len(source)==48 and len(processed)==15 and len(skipped)==33 and
        all(lab.taps[i]['busy']==1 for i in skipped) and lab.pending is None,
        'Legacy single-slot coverage differs from its discriminating regression')
 print(json.dumps({'source_pcm_blocks':len(source),'processed_pcm_blocks':len(processed),'skipped_pcm_blocks':len(skipped),
       'processed_source_indices':[source.index(i) for i in processed],
       'all_skips_observed_busy':True,'canonical_timing_and_output_unchanged':True,
       'mailbox_copies_including_silence':len(lab.copies),
       'reference_scene_canonical_sha256':hashlib.sha256(json.dumps(reference,sort_keys=True,separators=(',',':')).encode()).hexdigest(),
       'whole_device_equivalence_proven':False,'flashable_candidate_ready':False,
       'input_sha256':{'stock':hashlib.sha256(image).hexdigest(),'legacy_dsp':hashlib.sha256(binary).hexdigest()}},indent=2))

if __name__=='__main__':main()
