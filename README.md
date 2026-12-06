# Fermata by Sogi

**An in-game menu for [SymphonyRecomp](https://github.com/BlackLabelHQ/SymphonyRecomp): save states, rewind, frame unlock, cheats and quality of life options, in English and Arabic.**

*Fermata* is the musical sign for a pause: the menu pauses the game while it is open.

[العربية ↓](#العربية)

## Features

- **Save states** in 10 slots, saved right where you are, plus **rewind** (about a minute back)
- **Frame unlock** (fast forward), **screenshots**, **mute**, **restart** and **close game**
- **Cheats**: invincible, fly, no clip, speed, high jump, full heal, gold, level up, and a shortcut to the recomp's own cheat windows
- **Quality of life**: all of the recomp's QoL options as on / off rows
- Works with the recomp's **16:9 widescreen**: a loaded state keeps the right view
- Follows the recomp's **theme colours** and **interface scale**
- **Button pictures for your controller** (PlayStation 5, PlayStation 4 or Xbox), picked the same way as Oasis Play
- **Arabic + English** side by side, or **English only** (F1 → Mods → Fermata)

## Install

1. Download this repository (**Code → Download ZIP**) and unzip it.
2. Copy the `fermata` folder into the `mods` folder next to `sotn.exe`.
3. Start the game. Fermata is on by default (F1 → Mods to turn it off).

The game compiles the mod itself when it starts; nothing to build.

## Controls

| Controller | Opens the menu |
|---|---|
| PlayStation (DualSense / DualShock 4) | Touchpad |
| Xbox Series | Share |
| Any other pad | Select + Start (tap) |
| Keyboard | F2 |

| Shortcut | Does |
|---|---|
| Select + R1 | Save state |
| Select + L1 | Load state |
| Select + R2 (hold) | Frame unlock |
| Select + L2 (hold) | Rewind |
| Select + Start (hold) | Close the game |
| R3 / L3 (on release) | Save / load |
| F5 / F8 | Save / load |
| F6 / F7 | Previous / next slot |
| F3 / F4 (hold) | Rewind / frame unlock |
| F12 | Screenshot |

With no controller connected, the menu shows these keyboard keys instead of controller buttons (Enter to choose, Esc to go back).

A plain Select press still reaches the game (the map) when you let go. L3 + R3 together open the recomp's own menu.

In the menu: D-pad to move, ✕ / A to choose, ○ / B to go back, ← → to change a value. The slot shows when it was saved. Restart and Close need ✕ twice, so a stray press doesn't lose your progress. Rewind is on its shortcut only.

## Good to know

- Save during normal play, not in a loading screen or a menu.
- Music is not part of a state: after loading a state from another area the old music may play until the next area.
- Sound effects cut for a moment on load and rewind.
- States are kept in `savestates` next to the game, screenshots in `screenshots` (the game picture only, without the menu).
- A big update of the recomp can make older states unusable.

## How it works

The game is statically recompiled, so its call stack is a real C# call stack that can't be saved. Fermata only takes and applies states inside the SDK `VSync()` call the main loop makes once per frame, and only applies a state when the game is in the same `VSync()` call (same return address and stack pointer) as when it was taken. A state holds main RAM, scratchpad, CPU and GTE registers, VRAM, SPU RAM, the loaded code overlays and the recomp's widescreen state. Rewind keeps a ring of states that share unchanged 4 KB pages.

## Credits

- Fonts: English uses the recomp's own font; Arabic uses a font that comes with the system (Segoe UI on Windows). With no Arabic font the menu is English only.
- Button pictures: [Kenney Input Prompts](https://kenney.nl/assets/input-prompts), CC0 (`fermata/icons/CREDITS.txt`)
- Made with the help of Claude (Anthropic).

Fermata is not made by or affiliated with the SymphonyRecomp team; please don't ask them for help with it. You need your own legally owned copy of the game.

License: GPL-3.0.

---

<div dir="rtl">

## العربية

**قائمة داخل لعبة SymphonyRecomp: حفظ الحالة، الترجيع، فك الفريمات، الشيتات وتحسينات اللعب، بالعربي والإنجليزي.**

اسم *Fermata* يعني علامة الوقفة في النوتة الموسيقية: القائمة توقف اللعبة وقت ما تكون مفتوحة.

### المميزات

- **حفظ الحالة** في 10 خانات، يحفظ مكانك بالضبط، و**ترجيع** (حوالي دقيقة لورا)
- **فك الفريمات** (تسريع)، **تصوير الشاشة**، **كتم الصوت**، **إعادة اللعبة** و**إغلاقها**
- **شيتات**: لا يموت، طيران، اختراق الجدران، السرعة، قفز عالي، تعبئة الصحة، ذهب، رفع المستوى، واختصار لنوافذ الشيتات حقت الريكومب
- **تحسينات اللعب**: كل خيارات الريكومب شغّال / طافي
- يشتغل مع **16:9** حق الريكومب: الحالة اللي تحمّلها تحافظ على العرض الصحيح
- **ألوان ثيم الريكومب** و**مقياس الواجهة**
- **صور أزرار يدك** (PS5 أو PS4 أو Xbox) بنفس طريقة Oasis Play
- **عربي + English** جنب بعض، أو **English بس** (من F1 ← Mods ← Fermata)

### التثبيت

1. نزّل الريبو (**Code ← Download ZIP**) وفك الضغط.
2. انسخ مجلد `fermata` إلى مجلد `mods` جنب `sotn.exe`.
3. شغّل اللعبة. المود يتفعّل لحاله (تقدر تطفيه من F1 ← Mods).

### الأزرار

- **فتح القائمة:** التاتش باد (PlayStation)، Share (Xbox Series)، Select + Start ضغطة (باقي الأيادي)، F2 (الكيبورد)
- **Select + R1:** حفظ الحالة
- **Select + L1:** تحميل الحالة
- **Select + R2 مطوّل:** فك الفريمات
- **Select + L2 مطوّل:** ترجيع
- **Select + Start مطوّل:** إغلاق اللعبة
- **R3 / L3:** حفظ / تحميل
- **F5 / F8:** حفظ / تحميل، **F6 / F7:** الخانة، **F12:** تصوير الشاشة

ضغطة Select لحالها توصل للعبة (الخريطة) لما تفكها. L3 و R3 مع بعض يفتحون قائمة الريكومب نفسها.

في القائمة: الخانة تبين وقت الحفظ، وإعادة اللعبة وإغلاقها يبون ✕ مرتين عشان ضغطة غلط ما تضيّع لعبك. الترجيع بالاختصار بس.

### حلو تعرف

- احفظ وأنت تلعب، مو في شاشة تحميل أو قائمة.
- الموسيقى ما تنحفظ: لو حمّلت حالة من منطقة ثانية ممكن تكمل الموسيقى القديمة لين تغيّر المنطقة.
- أصوات المؤثرات تنقطع لحظة التحميل والترجيع.
- الحفظات في مجلد `savestates` جنب اللعبة، والصور في `screenshots` (صورة اللعبة بس بدون القائمة).
- تحديث كبير للريكومب ممكن يخرب الحفظات القديمة.

Fermata مو من فريق SymphonyRecomp ولا تابع لهم، فلا تطلب منهم مساعدة فيه. ولازم تكون عندك نسختك الأصلية من اللعبة.

</div>
