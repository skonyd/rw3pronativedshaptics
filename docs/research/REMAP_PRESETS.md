# M1–M6 ready-made layouts (RemapPresets.cs)

The Wolverine V3 Pro has six extra buttons: **M1 / M2**, the claw bumpers next to LB / RB (index fingers), and
**M3–M6**, the four rear paddles (middle fingers; M3 / M5 on the left, M4 / M6 on the right). The firmware maps each to
a gamepad function (class 0x02, command 0x0C, `WolverineRemapAndProfiles.BuildSetRemapArgs`), per onboard profile 1–4.

## The rule behind every layout

Put on the paddles what the right thumb would otherwise leave the camera / aim stick for: the face buttons. Stick
clicks (L3 sprint, R3 melee) also break aim, so they go on the claws. Sources agree on the principle and differ on the
exact order, so each layout is a starting point to change by hand:

* FPS: jump, crouch / slide and reload are the most common paddle inputs; jump and crouch on one side, weapon swap and
  reload on the other keeps the right thumb on the stick. Four-paddle FPS setups add a ping.
  ([EA forum, Apex Legends](https://forums.ea.com/discussions/apex-legends-general-discussion-en/xbox-elite-controller-paddles/5658882),
  [PC Gamer, Halo Infinite](https://www.pcgamer.com/best-halo-infinite-controller-settings),
  [SCUF](https://www.scufgaming.com/us/en/s/what-do-back-paddles-on-a-controller-actually-do))
* Action games: dodge, heal, lock-on, sprint, item use. Two paddles are easier to learn than four.
  ([How-To Geek](https://www.howtogeek.com/825846/do-you-need-paddles-on-your-game-controllers/))
* A layout that suits one game can hinder another (Halo vs. a fighting game), hence per-game profiles.

## Layouts

| Layout | M1 | M2 | M3 | M4 | M5 | M6 |
|---|---|---|---|---|---|---|
| FPS · Klasik | L3 sprint | R3 melee | A jump | X reload | B crouch | Y swap |
| FPS · Hareket Odaklı | L3 sprint | D-Pad ↑ ping | A jump | B slide | X reload | Y swap |
| FPS · Taktik / Nişancı | D-Pad ← | D-Pad → | A jump | B crouch | clutch | clutch |
| Aksiyon / RPG | D-Pad ↑ heal | D-Pad ↓ item | B dodge | A jump | X light | Y heavy |
| Üçüncü Şahıs Nişancı | L3 sprint | R3 melee | B cover / dodge | A interact | X reload | Y weapon |
| Yarış | View camera | D-Pad ↑ | X gear down | B gear up | A handbrake | Y rewind |
| Dövüş | LT | RT | X | Y | A | B |
| Sade · İki Pedal | off | off | A | B | off | off |
| Hepsi Kapalı | off | off | off | off | off | off |

"Clutch" is the firmware's sensitivity clutch (0x37): the aim stick slows down while the paddle is held.

## Per-game profiles

*Oyuna göre profil değiştir* (Tuşlar & Kısayollar → Arka tuşlar, with no button picked): a game bound to a profile slot switches the pad to that slot when
its window comes to the front (class 0x05, command 0x04; one command, the slot keeps its own M1–M6 and lighting).
Known games (`RemapPresets.SuggestFor`, by process name) get a layout suggested when they are bound.
