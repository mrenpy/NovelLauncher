import renpy, store
n = 0
p = renpy.game.persistent

# 1) persistent-флаги: взводим False->True у всего, что пахнет замком галереи.
keys = ('gallery','cg','unlock','seen','replay','music','scene','achieve','bonus','art','image')
try:
    for a in list(vars(p).keys()):
        al = a.lower()
        if a.startswith('__'): continue
        try:
            if any(k in al for k in keys) and getattr(p, a, None) is False:
                setattr(p, a, True); n += 1
        except Exception: pass
except Exception: pass

# 2) seen-регистры: все известные изображения и метки -> «просмотрено».
try:
    si = p._seen_images
    for img in list(renpy.display.image.images.keys()):
        try: si[img] = True; n += 1
        except Exception:
            try: si.add(img); n += 1
            except Exception: pass
except Exception: pass
try:
    sl = p._seen_labels
    for lb in list(renpy.get_all_labels()):
        try: sl[lb] = True; n += 1
        except Exception:
            try: sl.add(lb); n += 1
            except Exception: pass
except Exception: pass

# 3) штатная Gallery (renpy/common/00gallery.rpy): замки всегда «пройдены».
for cn in ('__GalleryButton','__GalleryImage','__GalleryArbitraryCondition',
           '__GalleryUnlockCondition','__GalleryAllPriorCondition'):
    cls = getattr(store, cn, None)
    if cls is None: continue
    for m in ('check','check_unlock'):
        if hasattr(cls, m):
            try: setattr(cls, m, lambda self, *a, **k: True); n += 1
            except Exception: pass

# 4) Missing unlock-ish persistent attrs read as True (flags absent until won).
try:
    pc = type(p)
    orig_getattr = getattr(pc, '__getattr__', None)
    def _nl_getattr(self, name):
        try:
            al = name.lower()
            if any(k in al for k in keys):
                return True
        except Exception:
            pass
        if orig_getattr is not None:
            return orig_getattr(self, name)
        raise AttributeError(name)
    pc.__getattr__ = _nl_getattr
    n += 1
except Exception: pass

try: renpy.save_persistent()
except Exception: pass
# Результат для дебага — общее число сработавших правок.
try: open(__import__('os').path.join(__import__('os').environ.get('TEMP','.'),'nl_unlock.log'),'w').write('n=%d' % n)
except Exception: pass
