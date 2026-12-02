# Разблокировка галереи Ren'Py — пункт меню оверлея NovelLauncher.
# Выполняется в главном потоке игры (насос оверлея). Работает на py2.7 (Ren'Py 7)
# и py3 (Ren'Py 8). Открывает то, что показывают галерея, Replay и Music Room,
# и не трогает сюжетные флаги:
#   1. все картинки игры — «просмотрены» (CG в галерее);
#   2. все метки — «пройдены» (Replay-сцены);
#   3. вся музыка — «прослушана» (Music Room);
#   4. условия штатной Gallery вида gallery.condition("...") — выполнены
#      (только внутри галереи и до перезапуска игры);
#   5. флаги persistent с gallery / cg / replay в начале имени или слова: False -> True.
# Перед первой правкой файлы persistent копируются в persistent.nl-backup.
# В nl_result — число изменений (оверлей показывает его в статусе).
import os, re, shutil
import renpy

rx = renpy.exports
p = renpy.game.persistent
nl_result = 0

# 0. Резервная копия persistent — один раз, состояние «до первой разблокировки».
dirs = [getattr(renpy.config, 'savedir', None),
        os.path.join(renpy.config.gamedir, 'saves')]
dirs += list(getattr(renpy.config, 'extra_savedirs', None) or [])
for d in dirs:
    if not d:
        continue
    src = os.path.join(d, 'persistent')
    try:
        if os.path.isfile(src) and not os.path.exists(src + '.nl-backup'):
            shutil.copy2(src, src + '.nl-backup')
    except Exception:
        pass

# 1. Картинки.
seen_images = getattr(p, '_seen_images', None)
if seen_images is not None:
    for img in list(renpy.display.image.images.keys()):
        if img not in seen_images:
            seen_images[img] = True
            nl_result += 1

# 2. Метки. В Ren'Py 8 ключи могут храниться хешем (config.hash_seen) —
#    штатная mark_label_seen (с 7.4.7) это учитывает; в старых версиях
#    seen_label проверяет имя метки в _seen_ever напрямую.
mark_label = getattr(rx, 'mark_label_seen', None)
seen_ever = getattr(p, '_seen_ever', None)
for lb in list(rx.get_all_labels()):
    if not hasattr(lb, 'startswith') or lb.startswith('_'):
        continue                      # служебные метки Ren'Py
    if rx.seen_label(lb):
        continue
    if mark_label is not None:
        mark_label(lb)
    elif seen_ever is not None:
        seen_ever[lb] = True
    else:
        continue
    nl_result += 1

# 3. Музыка. Префикс вида <loop 1.0> Ren'Py срезает сам при проверке.
mark_audio = getattr(rx, 'mark_audio_seen', None)
seen_audio = getattr(p, '_seen_audio', None)
for fn in list(rx.list_files()):
    if not fn.lower().endswith(('.ogg', '.opus', '.mp3', '.wav', '.flac', '.m4a')):
        continue
    if rx.seen_audio(fn):
        continue
    if mark_audio is not None:
        mark_audio(fn)
    elif seen_audio is not None:
        seen_audio[fn] = True
    else:
        continue
    nl_result += 1

# 4. Условия штатной галереи. Ren'Py переименовывает __GalleryArbitraryCondition
#    в _m1_00gallery__GalleryArbitraryCondition, поэтому ищем по окончанию имени.
#    Меняется только проверка в галерее, сами флаги игры остаются как были.
store = renpy.store
for name in list(vars(store).keys()):
    if not name.endswith('__GalleryArbitraryCondition'):
        continue
    cls = getattr(store, name, None)
    if isinstance(cls, type) and not getattr(cls, '_nl_open', False):
        cls.check = lambda self, all_prior=None: True
        cls._nl_open = True
        nl_result += 1

# 5. Флаги persistent «про галерею». Широкие подстроки (seen, scene, unlock…)
#    задевали сюжетные флаги вроде seen_true_end — их не трогаем.
gallery_flag = re.compile(r'(^|_)(gallery|cg|replay)', re.I)
for a in list(vars(p).keys()):
    if a.startswith('_') or not gallery_flag.search(a):
        continue
    if getattr(p, a, None) is False:
        setattr(p, a, True)
        nl_result += 1

if nl_result:
    try:
        rx.save_persistent()
    except Exception:
        pass
    rx.restart_interaction()
