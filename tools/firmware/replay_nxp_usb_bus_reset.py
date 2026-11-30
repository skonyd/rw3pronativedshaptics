"""Replay original USB IRQ reset notification and SDK cleanup, offline only."""
import argparse
import hashlib
import json
from pathlib import Path
import struct

from unicorn import UC_HOOK_CODE
from unicorn.arm_const import UC_ARM_REG_R0, UC_ARM_REG_R1, UC_ARM_REG_R2, UC_ARM_REG_PRIMASK
from nxp_usb_bus_reset import BusResetUsb, RESET_CHANGE, DEVICE_IRQ
from nxp_usb_audio_out import USB, USB_RAM, BIT, INDEX, ACTIVE, DEVICE, ENDPOINT, SETTINGS, word
from nxp_foreground_clock import ForegroundInstructionClock
from replay_nxp_calibration_time import CalibrationLab
from replay_nxp_usb_skip import SkipLab
from replay_nxp_usb_arrivals import slot, PRODUCED
from simulate_audio_haptics import RETURN, STOCK_SHA256, USB_RING, USB_RX, verify


class ResetLab(SkipLab):
    def __init__(self,image,dsp):
        CalibrationLab.__init__(self,image,dsp)
        self.usb=BusResetUsb(self)
        self.rx_callbacks,self.completions,self.notifications,self.callback_returns=[],[],[],[]
        self.cpu.hook_add(UC_HOOK_CODE,self.observe_receive,begin=USB_RX,end=USB_RX)
        self.cpu.hook_add(UC_HOOK_CODE,self.completion,begin=USB_RX,end=USB_RX)
        self.cpu.hook_add(UC_HOOK_CODE,self.notification,begin=0x23A24,end=0x23A24)
        self.cpu.hook_add(UC_HOOK_CODE,self.callback_return,begin=0x27A3E,end=0x27A3E)
        self.wait_clock=self.release_wait_clock=False
        self.instruction_clock=ForegroundInstructionClock(self)

    def notification(self,cpu,pc,size,data):
        self.notifications.append((cpu.reg_read(UC_ARM_REG_R0),cpu.reg_read(UC_ARM_REG_R1),cpu.reg_read(UC_ARM_REG_R2)))

    def callback_return(self,cpu,pc,size,data):self.callback_returns.append(cpu.reg_read(UC_ARM_REG_R0))


def cases(image,dsp):
    reports={}
    for name in ('armed','pending_pcm','gated','masked','repeat'):
        lab=ResetLab(image,dsp)
        if name=='pending_pcm':verify(lab.usb.receive(slot(0)),'Pending reset PCM was not accepted')
        if name=='gated':lab.cpu.mem_write(0x20000A59,b'\0')
        if name=='masked':lab.cpu.reg_write(UC_ARM_REG_PRIMASK,1)
        before=bytes(lab.cpu.mem_read(USB_RING,6144));produced=word(lab.cpu,PRODUCED)
        lab.usb.bus_reset()
        lab.instruction_clock.enabled=True
        if name=='masked':
            lab.irq.service(instruction_limit=300000)
            verify(not lab.notifications and lab.usb.registers[0]&RESET_CHANGE and
                   lab.usb.registers[0x20]&DEVICE_IRQ,'Masked reset notification ran early')
            lab.cpu.reg_write(UC_ARM_REG_PRIMASK,0)
        lab.irq.service(instruction_limit=300000)
        lab.instruction_clock.enabled=False
        verify(lab.notifications==[(DEVICE,1,0)] and lab.callback_returns==[5] and
               not lab.usb.registers[0]&RESET_CHANGE and not lab.usb.asserted(),
               'Original SDK reset or explicit application-callback rejection was not observed')
        verify(all(word(lab.cpu,USB_RAM+0x100+i*4)==(0 if i<4 else 0x40000000) for i in range(20)) and
               lab.cpu.mem_read(DEVICE+0x14,120)==bytes(120) and lab.cpu.mem_read(DEVICE+0x8E,1)==b'\2',
               'Stock reset did not clear endpoint descriptors/callback registrations')
        verify(lab.cpu.mem_read(USB_RING,6144)==before and word(lab.cpu,PRODUCED)==produced,
               'Reset delivered canceled/pending audio into the PCM ring')
        verify(not word(lab.cpu,lab.usb.descriptor)&ACTIVE,'Reset retained active audio descriptor')
        if name=='repeat':
            lab.usb.bus_reset();lab.instruction_clock.enabled=True
            lab.irq.service(instruction_limit=300000);lab.instruction_clock.enabled=False
            verify(lab.notifications==[(DEVICE,1,0)]*2 and lab.callback_returns==[5,5], 'Repeated reset invented callbacks or lost notification')
        reports[name]={'original_reset_notifications':len(lab.notifications),
            'application_callback_status':lab.callback_returns,'class_busy_after_reset':lab.cpu.mem_read(ENDPOINT+0x2A,1)[0],
            'descriptor_and_endpoint_table_cleared':True,'pending_pcm_discarded':True,
            'checked_irq_returns':lab.irq.checked_returns,'clock':lab.instruction_clock.report(),
            'application_reset_recovery_proven':False,'enumeration_or_authentication_proven':False}
    return reports


def main():
    p=argparse.ArgumentParser(description=__doc__);p.add_argument('stock',type=Path);p.add_argument('dsp',type=Path)
    a=p.parse_args();image,dsp=a.stock.read_bytes(),a.dsp.read_bytes()
    verify(hashlib.sha256(image).hexdigest()==STOCK_SHA256,'Unexpected stock firmware')
    print(json.dumps({'cases':cases(image,dsp),'whole_device_equivalence_proven':False,'flashable_candidate_ready':False,
        'full_usb_reset_recovery_proven':False,'input_sha256':{'stock':hashlib.sha256(image).hexdigest(),
        'legacy_dsp':hashlib.sha256(dsp).hexdigest()}},indent=2))


if __name__=='__main__':main()
