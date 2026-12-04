# -*- coding: utf-8 -*-
# NovelLauncher: агент оверлея внутри игры на Ren'Py (7.3 - 8.x, Python 2.7 и 3).
#
# Файл загружает overlay_xNN.dll: исполняет его как модуль sys.modules['_nl'] и
# вызывает install(). Из потока DLL выполняется только тело модуля (одни
# определения) и install() - он ставит «насос» pump() в config.periodic_callbacks.
# Всё, что трогает игру, делает главный поток Ren'Py на тике насоса (раз в 50 мс)
# или в обработчике события.
#
# Меню - один Displayable в отдельном контексте (как игровое меню и окна «да/нет»
# самого Ren'Py): в сохранения не попадает, игра под ним видна, ввод до игры не
# доходит. Объектов агента в store и persistent нет - сохранения грузятся и без него.
from __future__ import unicode_literals, division

import sys, os, io, json, time, re

VERSION = 1
q = []          # команды от потока DLL: (kind, payload, done, res, buf, cap)

PY2 = sys.version_info[0] == 2
try:
    _text = unicode                     # noqa: F821 (Python 2)
except NameError:
    _text = str


class _State(object):
    pass


S = _State()
S.ready = False             # первый тик в главном потоке выполнен
S.menu_open = False
S.menu = None               # открытый NLMenu
S.menu_cls = None
S.opts = {'skip': False, 'rollback': False, 'console': False}
S.orig = {}                 # что было в игре до наших правок: ключ -> значение
S.journal = {}              # что добавила разблокировка галереи
S.last_enforce = 0.0
S.afm_saved = None
S.made_console = False
S.console_cls = None
S.quit_req = False          # окно закрывают при открытом меню
S.menu_layer = None         # слой, на котором показано меню (для диагностики)
S.done = {}                 # действия, выполненные с открытия меню: id -> True
S.errors = 0
S.want = None               # когда DLL попросила открыть меню (ждём, что событие дойдёт)
S.want_tries = 0
S.after = None              # действие команды: выполняется после ответа DLL


def _fs(path):
    """Путь как текст. В Python 2 пути Ren'Py - байты в кодировке системы, и
    склейка их с текстом падает на кириллице (имя пользователя, папка игры)."""
    if isinstance(path, bytes):
        try:
            return path.decode(sys.getfilesystemencoding() or 'utf-8')
        except Exception:
            return path.decode('utf-8', 'replace')
    return path


# ----------------------------------------------------------------- журнал

def _log(msg):
    try:
        path = os.path.join(_fs(os.environ.get('TEMP', '.')), 'nl_overlay.log')
        try:
            if os.path.getsize(path) > 262144:
                os.remove(path)
        except Exception:
            pass
        f = io.open(path, 'a', encoding='utf-8')
        try:
            if not isinstance(msg, _text):
                msg = msg.decode('utf-8', 'replace')
            f.write(time.strftime('%Y-%m-%d %H:%M:%S ') + msg + '\n')
        finally:
            f.close()
    except Exception:
        pass


def _log_exc(where):
    S.errors += 1
    if S.errors > 50:
        return
    try:
        import traceback
        tb = traceback.format_exc()
        if not isinstance(tb, _text):
            tb = tb.decode('utf-8', 'replace')
        _log('[' + where + '] ' + tb)
    except Exception:
        pass


# ------------------------------------------------- установка (поток DLL)

def installed(cfg):
    cbs = getattr(cfg, 'periodic_callbacks', None)
    if isinstance(cbs, list):
        return pump in cbs
    return getattr(getattr(cfg, 'periodic_callback', None), '_nl_pump', None) is pump


def install(cfg):
    cbs = getattr(cfg, 'periodic_callbacks', None)
    if isinstance(cbs, list):
        stale = [c for c in cbs if getattr(c, '_nl_tag', False) and c is not pump]
        for c in stale:
            try:
                cbs.remove(c)
            except ValueError:
                pass
        if pump not in cbs:
            cbs.append(pump)
    else:
        old = getattr(cfg, 'periodic_callback', None)
        while getattr(old, '_nl_tag', False):
            old = getattr(old, '_nl_old', None)

        def chain(old=old):
            pump()
            if old is not None:
                old()
        chain._nl_tag = True
        chain._nl_pump = pump
        chain._nl_old = old
        cfg.periodic_callback = chain


# ------------------------------------------------------ насос (главный поток)

def pump():
    try:
        if not S.ready:
            _first_tick()
        while q:
            _run_item(q.pop(0))
            if S.after is not None:
                action, S.after = S.after, None
                _after_menu(action)
        now = time.time()
        if now - S.last_enforce >= 1.0:
            S.last_enforce = now
            _enforce()
        if S.want is not None and not S.menu_open:
            _want_tick(now)
    except Exception as e:
        if _is_control(e):
            raise
        _log_exc('pump')


pump._nl_tag = True


def _is_control(e):
    """Управляющие исключения Ren'Py (переход по метке, откат, выход) - не ошибки:
    их нужно пропустить дальше, в цикл игры."""
    try:
        import renpy
        # В Ren'Py 8 откат (RestartContext) наследует прямо от BaseException.
        return isinstance(e, renpy.game.CONTROL_EXCEPTIONS) or not isinstance(e, Exception)
    except Exception:
        return False


def _run_item(item):
    kind, payload, done, res, buf, cap = item
    rc, text = -6, ''
    pending = None
    try:
        if kind == 'py':
            import renpy
            ns = {'__name__': '_nl_cmd', 'renpy': renpy, 'rx': renpy.exports,
                  'store': renpy.store, 'nl': sys.modules.get('_nl')}
            eval(compile(payload, '<nl>', 'exec'), ns)
            rc = int(ns.get('nl_result', 0))
            text = ns.get('nl_text', '') or ''
        else:
            if isinstance(payload, bytes):
                payload = payload.decode('utf-8', 'replace')
            rc, text = _command(payload)
    except BaseException as e:
        if _is_control(e):
            pending, rc = e, 0      # команда выполнена: игра уходит по переходу
        else:
            _log_exc('cmd')
    _reply(done, res, buf, cap, rc, text)
    if pending is not None:
        raise pending


def _reply(done, res, buf, cap, rc, text):
    try:
        import ctypes
        if buf and cap:
            data = text if isinstance(text, bytes) else _text(text).encode('utf-8')
            data = data[:cap - 1]
            if data:
                ctypes.memmove(buf, data, len(data))
            ctypes.c_char.from_address(buf + len(data)).value = b'\0'
        if res:
            ctypes.c_long.from_address(res).value = rc
        if done:
            ctypes.c_long.from_address(done).value = 1
    except Exception:
        _log_exc('reply')


def _command(line):
    """Команды лаунчера и DLL. Возвращает (код, текст); код < 0 - ошибка."""
    parts = line.strip().split(None, 2)
    name = parts[0] if parts else ''
    if name == 'menu':
        _toggle_menu()
        return 0, ''
    if name == 'ping':
        return VERSION, ''
    if name == 'state':
        return 0, json.dumps(_state())
    if name == 'set' and len(parts) >= 3:
        ok, msg = set_feature(parts[1], parts[2] not in ('0', 'off', 'false'))
        return (1 if ok else 0), msg
    if name == 'do' and len(parts) >= 2:
        ok, msg, after = run_feature(parts[1])
        if ok and after:
            if S.menu_open:
                return 0, 'Сначала закройте меню оверлея.'
            S.after = after         # выполнит насос - уже после ответа на команду
        return (1 if ok else 0), msg
    return -6, 'unknown command'


def _first_tick():
    import renpy
    cfg = renpy.config
    # Имя события - до Keymap: иначе при config.developer=True каждое нажатие
    # клавиши давало бы «Invalid key specifier».
    if 'nl_menu' not in cfg.keymap:
        cfg.keymap['nl_menu'] = []
        _clear_keymap_cache()
    under = getattr(cfg, 'underlay', None)
    if isinstance(under, list):
        for d in [d for d in under if getattr(d, '_nl_tag', False)]:
            under.remove(d)
        km = renpy.display.behavior.Keymap(nl_menu=_open_menu)
        km._nl_tag = True
        under.append(km)
    _load_file()
    S.ready = True
    _enforce()
    _restart_interaction()      # underlay подхватывается на старте взаимодействия


def _clear_keymap_cache():
    try:
        import renpy
        renpy.display.behavior.clear_keymap_cache()
    except Exception:
        pass


def _restart_interaction():
    try:
        import renpy
        renpy.exports.restart_interaction()
    except Exception:
        pass


# ------------------------------------------------- файл настроек и журнала
# Лежит в папке сохранений игры, рядом с persistent: настройки - на игру.

def _file_path():
    import renpy
    d = getattr(renpy.config, 'savedir', None)
    if not d:
        return None
    return os.path.join(_fs(d), 'nl_overlay.json')


def _enc(x):
    if isinstance(x, tuple):
        return {'t': [_enc(i) for i in x]}
    if isinstance(x, bool) or x is None:
        return x
    if isinstance(x, _text):
        return x
    if isinstance(x, bytes):
        try:
            return {'b': x.decode('utf-8')}
        except Exception:
            return {'r': repr(x)}
    if isinstance(x, (int, float)):
        return x
    try:
        if isinstance(x, long):            # noqa: F821 (Python 2)
            return {'l': str(x)}
    except NameError:
        pass
    return {'r': repr(x)}


_MISSING = object()


def _dec(x):
    if isinstance(x, dict):
        if 't' in x:
            items = [_dec(i) for i in x['t']]
            if any(i is _MISSING for i in items):
                return _MISSING
            return tuple(items)
        if 'b' in x:
            return x['b'].encode('utf-8') if PY2 else x['b']
        if 'l' in x:
            return int(x['l'])
        return _MISSING
    return x


def _load_file():
    path = _file_path()
    if not path or not os.path.isfile(path):
        return
    try:
        f = io.open(path, 'r', encoding='utf-8')
        try:
            data = json.loads(f.read())
        finally:
            f.close()
        for k in S.opts:
            S.opts[k] = bool(data.get('opts', {}).get(k, False))
        j = {}
        for k, items in (data.get('journal') or {}).items():
            vals = [_dec(i) for i in items]
            j[k] = [v for v in vals if v is not _MISSING]
        S.journal = j
    except Exception:
        _log_exc('load')


def _save_file():
    path = _file_path()
    if not path:
        return
    try:
        empty = not any(S.opts.values()) and not any(S.journal.values())
        if empty:
            if os.path.isfile(path):
                os.remove(path)
            return
        data = {'v': 1, 'opts': S.opts,
                'journal': dict((k, [_enc(i) for i in v]) for k, v in S.journal.items())}
        text = json.dumps(data)
        if not isinstance(text, _text):
            text = text.decode('ascii')
        tmp = path + '.tmp'
        f = io.open(tmp, 'w', encoding='utf-8')
        try:
            f.write(text)
        finally:
            f.close()
        if os.path.exists(path):
            os.remove(path)
        os.rename(tmp, path)
    except Exception:
        _log_exc('save')


# ------------------------------------------------------- правки игры

_KEYS = {
    'toggle_skip': ['K_TAB'],
    'skip': ['K_LCTRL', 'K_RCTRL'],
    'rollback': ['K_PAGEUP', 'repeat_K_PAGEUP', 'mousedown_4'],
    'rollforward': ['K_PAGEDOWN', 'repeat_K_PAGEDOWN', 'mousedown_5'],
    'console': ['shift_K_o', 'alt_shift_K_o'],
}


def _remember(key, value):
    if key not in S.orig:
        S.orig[key] = value


def _set_cfg(name, value):
    import renpy
    cfg = renpy.config
    cur = getattr(cfg, name, None)
    if cur != value:
        _remember('cfg.' + name, cur)
        setattr(cfg, name, value)
        return True
    return False


def _set_store(name, value):
    import renpy
    cur = getattr(renpy.store, name, None)
    if cur is not value:
        _remember('store.' + name, cur)
        setattr(renpy.store, name, value)
        return True
    return False


def _ensure_keys(names):
    import renpy
    km = renpy.config.keymap
    changed = False
    for n in names:
        if not km.get(n):
            _remember('key.' + n, km.get(n))
            km[n] = list(_KEYS[n])
            changed = True
    if changed:
        _clear_keymap_cache()


def _restore(keys):
    """Возвращает игре запомненные значения с этими ключами."""
    import renpy
    keys_changed = False
    for key in [k for k in S.orig if k in keys]:
        value = S.orig.pop(key)
        kind, name = key.split('.', 1)
        try:
            if kind == 'cfg':
                setattr(renpy.config, name, value)
            elif kind == 'store':
                setattr(renpy.store, name, value)
            elif kind == 'key':
                if value is None:
                    renpy.config.keymap.pop(name, None)
                else:
                    renpy.config.keymap[name] = value
                keys_changed = True
        except Exception:
            _log_exc('restore')
    if keys_changed:
        _clear_keymap_cache()


# --- пропуск

def _skip_native():
    import renpy
    return bool(renpy.config.allow_skipping and getattr(renpy.store, '_skipping', True))


def _skip_apply():
    _set_cfg('allow_skipping', True)
    _set_cfg('fast_skipping', True)
    _set_store('_skipping', True)
    _ensure_keys(['toggle_skip', 'skip'])


def _skip_restore():
    _restore(['cfg.allow_skipping', 'cfg.fast_skipping', 'store._skipping',
              'key.toggle_skip', 'key.skip'])
    import renpy
    if not _skip_native():
        renpy.config.skipping = None


# --- откат

def _rollback_native():
    import renpy
    cfg = renpy.config
    return bool(cfg.rollback_enabled and getattr(renpy.store, '_rollback', True)
                and cfg.hard_rollback_limit > 0 and cfg.keymap.get('rollback'))


def _rollback_apply():
    import renpy
    cfg = renpy.config
    _set_cfg('rollback_enabled', True)
    _set_store('_rollback', True)
    if cfg.hard_rollback_limit < 100:
        _set_cfg('hard_rollback_limit', 100)
    if cfg.rollback_length < 128:
        _set_cfg('rollback_length', 128)
    _ensure_keys(['rollback', 'rollforward'])


def _rollback_restore():
    _restore(['cfg.rollback_enabled', 'store._rollback', 'cfg.hard_rollback_limit',
              'cfg.rollback_length', 'key.rollback', 'key.rollforward'])


def _is_engine_node(name):
    """Оператор из скриптов самого Ren'Py (запуск игры, главное меню)."""
    if isinstance(name, tuple) and name:
        fn = name[0]
        if isinstance(fn, bytes):
            fn = fn.decode('utf-8', 'replace')
        if not isinstance(fn, _text):
            return False
        fn = fn.replace('\\', '/')
        return fn.startswith('renpy/common/') or '/renpy/common/' in fn or fn.startswith('common/')
    if isinstance(name, bytes):
        name = name.decode('utf-8', 'replace')
    if isinstance(name, _text):
        return name.startswith('_')
    return False


def _unblock():
    """Разово возвращает шаги отката, закрытые игрой (block_rollback, fix_rollback)."""
    import renpy
    log = renpy.game.log
    entries = list(getattr(log, 'log', None) or [])
    unfixed = 0
    for rb in entries:
        if getattr(rb, 'fixed', False) is True:
            rb.fixed = False
            unfixed += 1
    for fw in list(getattr(log, 'forward', None) or []):
        if getattr(fw, 'fixed', False) is True:
            try:
                fw.fixed = False
                unfixed += 1
            except Exception:
                pass
    if getattr(log, 'fixed_rollback_boundary', None) is not None:
        log.fixed_rollback_boundary = None
        unfixed += 1

    total = 0       # жёстких контрольных точек в истории
    game = 0        # из них - после начала самой игры
    boundary = False
    for rb in reversed(entries):
        if not getattr(rb, 'hard_checkpoint', False):
            continue
        total += 1
        ctx = getattr(rb, 'context', None)
        if boundary or _is_engine_node(getattr(ctx, 'current', None)):
            boundary = True
        else:
            game += 1
    # Текущую реплику откатить нельзя - шаг назад ведёт к предыдущей.
    limit = min(max(game - 1, 0), renpy.config.hard_rollback_limit)
    before = log.rollback_limit
    if limit > before:
        log.rollback_limit = limit
        if hasattr(log, 'rollback_block'):
            log.rollback_block = max(total - limit, 0)
    steps = max(limit, before)
    if steps <= 0:
        return False, 'Игра стёрла историю — возвращаться некуда.'
    msg = 'Шагов назад доступно: %d.' % steps
    if unfixed:
        msg += ' Выборы снова можно менять.'
    elif limit <= before:
        msg = 'Блока нет. ' + msg
    return True, msg


# --- консоль

def _console_store():
    import renpy
    return getattr(renpy.store, '_console', None)


def _console_native():
    import renpy
    c = _console_store()
    return bool(c is not None and getattr(c, 'console', None) is not None
                and (renpy.config.console or renpy.config.developer))


def _console_class(c):
    """Консоль, которая не попадает в сохранения: вместо неё записывается None,
    как в игре без оверлея. Иначе сохранение, сделанное с включённой консолью,
    несло бы объект консоли и в игру без оверлея."""
    cls = S.console_cls
    if cls is None or cls.__bases__[0] is not c.DebugConsole:
        class NLConsole(c.DebugConsole):
            def __reduce__(self):
                return (time.sleep, (0,))       # при загрузке даёт None

            def __reduce_ex__(self, protocol):
                return (time.sleep, (0,))
        cls = S.console_cls = NLConsole
    return cls


def _console_apply():
    c = _console_store()
    if c is None or not hasattr(c, 'DebugConsole'):
        return False
    _set_cfg('console', True)
    if getattr(c, 'console', None) is None:
        # Ren'Py создаёт объект консоли только при запуске игры. Он лежит в store,
        # поэтому после загрузки старого сохранения пропадает - создаём снова.
        c.console = _console_class(c)()
        S.made_console = True
    _ensure_keys(['console'])
    # Ren'Py до 7.4 открывает консоль по 'shift_O' - по набранной букве, и в русской
    # раскладке это не срабатывает. Добавляем клавишу, не зависящую от раскладки.
    import renpy
    km = renpy.config.keymap
    cur = km.get('console') or []
    if 'shift_K_o' not in cur:
        _remember('key.console', list(cur))
        km['console'] = list(cur) + ['shift_K_o']
        _clear_keymap_cache()
    return True


def _console_restore():
    _restore(['cfg.console', 'key.console'])
    c = _console_store()
    import renpy
    if S.made_console and c is not None and not (renpy.config.console or renpy.config.developer):
        c.console = None
    S.made_console = False


# --- настройки самой игры

def _prefs():
    import renpy
    return renpy.game.preferences


def _unseen_on():
    return bool(getattr(_prefs(), 'skip_unseen', False))


def _auto_on():
    p = _prefs()
    return bool(getattr(p, 'afm_enable', True) and getattr(p, 'afm_time', 0))


def _auto_set(on):
    import renpy
    p = _prefs()
    if on:
        p.afm_enable = True
        if not getattr(p, 'afm_time', 0):
            p.afm_time = S.afm_saved or getattr(renpy.config, 'default_afm_time', None) or 15
    elif getattr(p, 'using_afm_enable', False):
        p.afm_enable = False
    else:
        S.afm_saved = getattr(p, 'afm_time', 0) or None
        p.afm_time = 0


_APPLY = {'skip': _skip_apply, 'rollback': _rollback_apply, 'console': _console_apply}
_RESTORE = {'skip': _skip_restore, 'rollback': _rollback_restore, 'console': _console_restore}
_NATIVE = {'skip': _skip_native, 'rollback': _rollback_native, 'console': _console_native}


def _enforce():
    """Включённые переключатели держатся: игра, загрузка и откат их не сбрасывают."""
    if not S.ready:
        return
    for key in ('skip', 'rollback', 'console'):
        if S.opts.get(key):
            try:
                _APPLY[key]()
            except Exception:
                _log_exc('enforce ' + key)


# --- галерея

_AUDIO_EXT = ('.ogg', '.opus', '.mp3', '.wav', '.flac', '.m4a')
_GALLERY_FLAG = re.compile(r'(^|_)(gallery|cg|replay)', re.I)


def _journal_add(kind, items):
    cur = S.journal.setdefault(kind, [])
    known = set()
    for i in cur:
        try:
            known.add(i)
        except TypeError:
            pass
    for i in items:
        if i not in known:
            cur.append(i)


def _backup_persistent():
    import renpy, shutil
    cfg = renpy.config
    dirs = [getattr(cfg, 'savedir', None), os.path.join(_fs(cfg.gamedir), 'saves')]
    dirs += list(getattr(cfg, 'extra_savedirs', None) or [])
    dirs = [_fs(d) for d in dirs if d]
    for attempt in (0, 1):
        found = False
        for d in dirs:
            if not d:
                continue
            src = os.path.join(d, 'persistent')
            try:
                if os.path.isfile(src):
                    found = True
                    if not os.path.exists(src + '.nl-backup'):
                        shutil.copy2(src, src + '.nl-backup')
            except Exception:
                pass
        if found or attempt:
            break
        # Игра ещё не записывала persistent (первый запуск) - пусть запишет.
        try:
            renpy.exports.save_persistent()
        except Exception:
            break


def _unlock():
    """Открывает то, что показывают галерея, Replay и Music Room. Сюжетные флаги
    не трогает. Всё добавленное пишет в журнал - его отменяет _undo()."""
    import renpy
    rx = renpy.exports
    p = renpy.game.persistent
    count = 0
    _backup_persistent()

    seen_images = getattr(p, '_seen_images', None)
    if seen_images is not None:
        added = []
        for img in list(renpy.display.image.images.keys()):
            if img not in seen_images:
                seen_images[img] = True
                added.append(img)
        _journal_add('images', added)
        count += len(added)

    # Метки: в Ren'Py 8 ключи могут быть хешами (config.hash_seen) - штатная
    # mark_label_seen это учитывает, а добавленное находим по разнице ключей.
    seen_ever = getattr(p, '_seen_ever', None)
    if seen_ever is not None:
        before = set(seen_ever.keys())
        mark = getattr(rx, 'mark_label_seen', None)
        for lb in list(rx.get_all_labels()):
            if not hasattr(lb, 'startswith') or lb.startswith('_'):
                continue
            if rx.seen_label(lb):
                continue
            if mark is not None:
                mark(lb)
            else:
                seen_ever[lb] = True
        added = [k for k in seen_ever.keys() if k not in before]
        _journal_add('labels', added)
        count += len(added)

    seen_audio = getattr(p, '_seen_audio', None)
    if seen_audio is not None:
        before = set(seen_audio.keys())
        mark = getattr(rx, 'mark_audio_seen', None)
        for fn in list(rx.list_files()):
            if not fn.lower().endswith(_AUDIO_EXT):
                continue
            if rx.seen_audio(fn):
                continue
            if mark is not None:
                mark(fn)
            else:
                seen_audio[fn] = True
        added = [k for k in seen_audio.keys() if k not in before]
        _journal_add('audio', added)
        count += len(added)

    # Условия штатной галереи: gallery.condition("..."). Ren'Py переименовывает
    # класс в _m1_00gallery__GalleryArbitraryCondition. Действует до выхода из игры.
    for name in list(vars(renpy.store).keys()):
        if not name.endswith('__GalleryArbitraryCondition'):
            continue
        cls = getattr(renpy.store, name, None)
        if isinstance(cls, type) and not cls.__dict__.get('_nl_open', False):
            cls._nl_check = cls.__dict__.get('check')
            cls.check = lambda self, all_prior=None: True
            cls._nl_open = True
            count += 1

    # Флаги persistent «про галерею». Широкие подстроки (seen, scene, unlock)
    # задевали бы сюжетные флаги вроде seen_true_end.
    flags = []
    for a in list(vars(p).keys()):
        if a.startswith('_') or not _GALLERY_FLAG.search(a):
            continue
        if getattr(p, a, None) is False:
            setattr(p, a, True)
            flags.append(a)
    _journal_add('flags', flags)
    count += len(flags)

    if count:
        _save_file()
        try:
            rx.save_persistent()
        except Exception:
            pass
    return count


def _journal_size():
    return sum(len(v) for v in S.journal.values())


def _patched_gallery():
    import renpy
    out = []
    for name in list(vars(renpy.store).keys()):
        cls = getattr(renpy.store, name, None)
        if isinstance(cls, type) and cls.__dict__.get('_nl_open', False):
            out.append(cls)
    return out


def _undo():
    """Убирает ровно то, что добавила разблокировка."""
    import renpy
    p = renpy.game.persistent
    count = 0
    for kind, attr in (('images', '_seen_images'), ('labels', '_seen_ever'), ('audio', '_seen_audio')):
        d = getattr(p, attr, None)
        if d is None:
            continue
        for k in S.journal.get(kind, []):
            try:
                if k in d:
                    del d[k]
                    count += 1
            except Exception:
                pass
    for a in S.journal.get('flags', []):
        if getattr(p, a, None) is True:
            setattr(p, a, False)
            count += 1
    for cls in _patched_gallery():
        orig = cls.__dict__.get('_nl_check')
        try:
            if orig is not None:
                cls.check = orig
            else:
                del cls.check
            cls._nl_open = False
            count += 1
        except Exception:
            pass
    S.journal = {}
    _save_file()
    try:
        renpy.exports.save_persistent()
    except Exception:
        pass
    return count


# --------------------------------------------------------- пункты меню

def _row_override(fid, label, hint_on, hint_off, hint_native, native_text):
    if S.opts.get(fid):
        return {'id': fid, 'kind': 'switch', 'label': label, 'state': 'on', 'hint': hint_on}
    try:
        native = _NATIVE[fid]()
    except Exception:
        native = False
    if native:
        return {'id': fid, 'kind': 'switch', 'label': label, 'state': 'native',
                'hint': hint_native, 'value': native_text}
    return {'id': fid, 'kind': 'switch', 'label': label, 'state': 'off', 'hint': hint_off}


def features():
    """Пункты меню по порядку: секции, переключатели, действия."""
    rows = []
    skip_ok = S.opts.get('skip') or _skip_native()
    back_ok = S.opts.get('rollback') or _rollback_native()

    rows.append({'kind': 'section', 'label': 'ЧТЕНИЕ'})
    rows.append(_row_override(
        'skip', 'Пропуск текста',
        'Tab включает и выключает пропуск, Ctrl — пока держите.',
        'Игра запрещает пропуск. Включите, чтобы разрешить.',
        'Игра сама разрешает пропуск: Tab или Ctrl.', 'и так работает'))
    rows.append({'id': 'unseen', 'kind': 'switch', 'label': 'Пропускать непрочитанное',
                 'state': 'on' if _unseen_on() else 'off',
                 'hint': 'Настройка самой игры: пропуск не останавливается на новом тексте.'})
    hint = 'Быстрый пропуск до ближайшего выбора.'
    if not _unseen_on():
        hint += ' На непрочитанном тексте остановится.'
    rows.append({'id': 'tochoice', 'kind': 'action', 'label': 'До следующего выбора',
                 'state': 'ready' if skip_ok else 'disabled',
                 'hint': hint if skip_ok else 'Сначала включите «Пропуск текста».'})
    rows.append({'id': 'auto', 'kind': 'switch', 'label': 'Авточтение',
                 'state': 'on' if _auto_on() else 'off',
                 'hint': 'Настройка самой игры: реплики листаются сами.'})

    rows.append({'kind': 'section', 'label': 'ОТКАТ'})
    rows.append(_row_override(
        'rollback', 'Откат назад',
        'Колесо мыши вверх или PageUp возвращают к прошлым репликам.',
        'Игра запрещает откат. Включите, чтобы разрешить.',
        'Игра сама разрешает откат: колесо вверх или PageUp.', 'и так работает'))
    rows.append({'id': 'unblock', 'kind': 'action', 'label': 'Снять блок отката',
                 'state': 'ready' if back_ok else 'disabled',
                 'hint': ('Разово возвращает шаги назад, если игра закрыла их после выбора.'
                          if back_ok else 'Сначала включите «Откат назад».')})

    rows.append({'kind': 'section', 'label': 'ГАЛЕРЕЯ'})
    rows.append({'id': 'unlock', 'kind': 'action', 'label': 'Открыть галерею и сцены',
                 'state': 'ready',
                 'hint': 'CG, сцены Replay и музыка в галерее игры. Сюжетные флаги не меняются.'})
    n = _journal_size() + len(_patched_gallery())
    rows.append({'id': 'undo', 'kind': 'action', 'label': 'Вернуть как было',
                 'state': 'ready' if n else 'disabled', 'glyph': '↺',
                 'hint': ('Убирает всё, что открыл оверлей: %d.' % n) if n else 'Отменять нечего.'})

    rows.append({'kind': 'section', 'label': 'РАЗРАБОТЧИК'})
    c = _console_store()
    if c is not None and hasattr(c, 'DebugConsole'):
        rows.append(_row_override(
            'console', 'Консоль',
            'Shift+O в игре открывает консоль Ren\'Py.',
            'Консоль Ren\'Py выключена. Включите, чтобы открывать её по Shift+O.',
            'Консоль включена самой игрой: Shift+O.', 'уже включена'))
        rows.append({'id': 'openconsole', 'kind': 'action', 'label': 'Открыть консоль',
                     'state': 'ready',
                     'hint': 'Вход в консоль возвращает игру к началу текущей реплики.'})
    else:
        rows.append({'id': 'console', 'kind': 'switch', 'label': 'Консоль', 'state': 'disabled',
                     'hint': 'В этой версии Ren\'Py консоли нет.'})
    for r in rows:
        if S.done.get(r.get('id')) and r.get('state') == 'ready':
            r['state'] = 'done'
    return rows


def set_feature(fid, on):
    """Переключатель. Возвращает (успех, сообщение)."""
    on = bool(on)
    if fid in S.opts:
        if on:
            if _APPLY[fid]() is False:
                return False, 'Не получилось включить.'
            S.opts[fid] = True
        else:
            S.opts[fid] = False
            _RESTORE[fid]()
        _save_file()
        return True, ''
    if fid == 'unseen':
        _prefs().skip_unseen = on
        return True, ''
    if fid == 'auto':
        _auto_set(on)
        return True, ''
    return False, 'Неизвестный пункт.'


def run_feature(fid):
    """Действие. Возвращает (успех, сообщение, что сделать после закрытия меню)."""
    row = None
    for r in features():
        if r.get('id') == fid:
            row = r
    if row is None or row.get('kind') != 'action':
        return False, 'Неизвестный пункт.', None
    if row.get('state') == 'disabled':
        return False, row.get('hint', ''), None
    if fid == 'tochoice':
        return True, '', 'tochoice'
    if fid == 'unblock':
        ok, msg = _unblock()
        return ok, msg, None
    if fid == 'unlock':
        n = _unlock()
        S.done['unlock'] = True
        return True, ('Готово, изменений: %d.' % n) if n else 'Всё уже открыто.', None
    if fid == 'undo':
        n = _undo()
        S.done.pop('unlock', None)
        return True, 'Возвращено: %d.' % n, None
    if fid == 'openconsole':
        if not _console_native():       # иначе консоль уже есть - переключатель не трогаем
            ok, msg = set_feature('console', True)
            if not ok:
                return False, msg, None
        return True, '', 'console'
    return False, 'Неизвестный пункт.', None


def _after_menu(action):
    """Действия, которые выполняются в самой игре, уже после закрытия меню."""
    import renpy
    if action == 'tochoice':
        renpy.config.skipping = 'fast'
        _restart_interaction()
    elif action == 'console':
        c = _console_store()
        if c is not None and getattr(c, 'console', None) is not None:
            c.enter()


def _state():
    import renpy, threading
    rows = []
    for r in features():
        rows.append({'id': r.get('id'), 'kind': r['kind'], 'state': r.get('state')})
    out = {'v': VERSION, 'renpy': renpy.version_only, 'py': sys.version_info[0],
           'ready': S.ready, 'menu': S.menu_open, 'opts': S.opts, 'rows': rows,
           'journal': _journal_size(), 'errors': S.errors,
           'thread': threading.current_thread().name,
           'screen': [renpy.config.screen_width, renpy.config.screen_height]}
    m = S.menu
    if m is not None:
        out['focus'] = m.focus_id()
        out['layer'] = S.menu_layer
        out['msg'] = m.msg
        out['rects'] = m.rects()
    return out


# ------------------------------------------------------------- меню

def _toggle_menu():
    """Команда DLL (Shift+Tab). Событие доходит либо до открытого меню (закрыть),
    либо до нашего Keymap в config.underlay (открыть)."""
    if not S.menu_open:
        S.want = time.time()
        S.want_tries = 0
    _queue_menu_event()


def _queue_menu_event():
    import renpy
    try:
        renpy.exports.queue_event('nl_menu')
    except Exception:
        import pygame_sdl2 as pygame
        ev = pygame.event.Event(renpy.display.core.EVENTNAME, {'eventnames': ['nl_menu'], 'up': False})
        pygame.event.post(ev)


def _want_tick(now):
    """Событие nl_menu никто не взял: поверх игры модальный экран, идёт переход
    или открыто меню самой игры (там Ren'Py отключает config.underlay). Во время
    перехода повторяем событие, иначе открываем меню прямо отсюда."""
    if now - S.want < 0.12:
        return
    import renpy
    in_menu = False
    try:
        ctx = renpy.game.context()
        in_menu = bool(getattr(ctx, '_menu', False) or getattr(ctx, '_main_menu', False))
    except Exception:
        pass
    if in_menu or S.want_tries >= 4:
        S.want = None
        _open_menu()
    else:
        S.want = now
        S.want_tries += 1
        _queue_menu_event()


def _open_menu():
    """Обработчик события nl_menu в игре. Меню живёт в новом контексте."""
    if S.menu_open:
        return
    S.want = None
    import renpy
    cfg = renpy.config
    S.menu_open = True
    S.quit_req = False
    S.done = {}
    result = None
    # Экраны игры (текстбокс, быстрое меню) под нашим меню не убираем.
    old_clear = cfg.context_clear_layers
    cfg.context_clear_layers = []
    try:
        result = renpy.game.invoke_in_new_context(_menu_main, old_clear)
    finally:
        cfg.context_clear_layers = old_clear
        S.menu_open = False
        S.menu = None
        S.want = None
    if S.quit_req:
        S.quit_req = False
        action = getattr(cfg, 'quit_action', None)
        if action is not None:
            renpy.display.behavior.run(action)
        return
    if isinstance(result, tuple) and len(result) == 2 and result[0] == 'after':
        _after_menu(result[1])


def _menu_main(old_clear):
    import renpy
    cfg = renpy.config
    cfg.context_clear_layers = old_clear
    cfg.skipping = None
    menu = _menu_class()()
    S.menu = menu

    def overlay():
        renpy.ui.add(menu)

    # Меню кладём на самый верхний слой игры: так оно рисуется поверх всего и
    # первым получает ввод. В Ren'Py 7.7+/8.2+ это слой top (на нём игры держат
    # то, что видно всегда), в старых версиях - overlay. Слои overlay и transient
    # Ren'Py пересобирает на каждом взаимодействии, поэтому на overlay меню
    # добавляет функция из config.overlay_functions.
    layers = list(cfg.layers) + list(getattr(cfg, 'top_layers', None) or [])
    top = layers[-1] if layers else None
    rebuilt = (list(getattr(cfg, 'overlay_layers', None) or [])
               + list(getattr(cfg, 'transient_layers', None) or []))
    on_layer = False
    if top is not None and top not in rebuilt:
        try:
            renpy.game.context().scene_lists.add(top, menu, '_nl_menu', 2 ** 30)
            on_layer = True
        except Exception:
            _log_exc('layer')
    old_suppress = False
    if not on_layer:
        cfg.overlay_functions.append(overlay)
        # Игра могла выключить оверлей-слой (store.suppress_overlay) - без него
        # меню не нарисуется. Значение возвращаем как было.
        old_suppress = getattr(renpy.store, 'suppress_overlay', False)
        if old_suppress:
            renpy.store.suppress_overlay = False
    S.menu_layer = top if on_layer else 'overlay'
    # Закрытие окна при открытом меню: вопрос «выйти?» игра показала бы под нашим
    # меню, где на него не ответить. Закрываем меню, а вопрос задаём уже в игре.
    old_quit = getattr(cfg, 'quit_action', None)

    def on_quit():
        S.quit_req = True
        _queue_menu_event()

    if old_quit is not None:
        cfg.quit_action = on_quit
    try:
        # Запасной выход на случай, если слой overlay в игре не показывается.
        renpy.ui.keymap(nl_menu=renpy.ui.returns('close'), game_menu=renpy.ui.returns('close'))
        # suppress_window: иначе Ren'Py показал бы пустое окно диалога поверх
        # текущей реплики (в новом контексте окно считается ещё не показанным).
        return renpy.ui.interact(suppress_overlay=False, suppress_underlay=True,
                                 suppress_window=True)
    finally:
        if old_quit is not None and cfg.quit_action is on_quit:
            cfg.quit_action = old_quit
        if old_suppress:
            renpy.store.suppress_overlay = old_suppress
        try:
            cfg.overlay_functions.remove(overlay)
        except ValueError:
            pass


C_DIM = '#00000050'
C_PANEL = '#161a21f7'
C_BORDER = '#ffffff2e'
C_HOVER = '#ffffff14'
C_FOCUS = '#ffffff24'
C_ACCENT = '#5e9e2f'
C_ITEM = '#ffffffe6'
C_SECTION = '#ffffff99'
C_HINT = '#ffffffb3'
C_OFF = '#ffffff66'
C_TRACK = '#ffffff33'
C_OK = '#9bd46a'
C_ERR = '#ff8a80'
C_KNOB = '#ffffff'

FONT = 'DejaVuSans.ttf'
FONT_BOLD = 'DejaVuSans-Bold.ttf'


def _menu_class():
    if S.menu_cls is not None:
        return S.menu_cls
    import renpy
    import pygame_sdl2 as pygame

    Displayable = renpy.display.core.Displayable
    Render = renpy.display.render.Render
    render = renpy.display.render.render
    redraw = renpy.display.render.redraw
    Solid = renpy.display.imagelike.Solid
    Text = renpy.text.text.Text
    Ignore = renpy.display.core.IgnoreEvent
    EVENTNAME = renpy.display.core.EVENTNAME
    bold_ok = renpy.exports.loadable(FONT_BOLD)

    class NLMenu(Displayable):
        """Шторка справа: список пунктов, подсказка, клавиши. Рисует и разбирает
        ввод сам, поэтому не зависит от стилей и экранов игры."""

        def __init__(self):
            super(NLMenu, self).__init__()
            self.rows = features()
            self.focus = self.first_focusable()
            self.hover = None           # 'x' или индекс пункта под курсором
            self.down = None
            self.msg = None             # (текст, ошибка) - итог последнего действия
            self.geo = None
            self.texts = {}
            self.solids = {}
            self.title = self.game_title()

        # --- данные

        def game_title(self):
            cfg = renpy.config
            name = getattr(cfg, 'name', None) or getattr(cfg, 'window_title', None) or 'Ren\'Py'
            if isinstance(name, bytes):
                name = name.decode('utf-8', 'replace')
            name = _text(name)
            if len(name) > 28:
                name = name[:27] + '…'
            return name.replace('{', '{{')

        def focusable(self, i):
            return isinstance(i, int) and 0 <= i < len(self.rows) and self.rows[i]['kind'] != 'section'

        def first_focusable(self):
            for i in range(len(self.rows)):
                if self.focusable(i):
                    return i
            return -1

        def focus_id(self):
            return self.rows[self.focus].get('id') if self.focusable(self.focus) else None

        def refresh(self):
            self.rows = features()
            if not self.focusable(self.focus):
                self.focus = self.first_focusable()
            redraw(self, 0)

        def move(self, step):
            n = len(self.rows)
            i = self.focus
            for _ in range(n):
                i = (i + step) % n
                if self.focusable(i):
                    break
            if i != self.focus:
                self.focus = i
                self.msg = None
                redraw(self, 0)

        def activate(self, i):
            """Enter или клик по пункту. Возвращает значение, если меню пора закрыть."""
            if not self.focusable(i):
                return None
            row = self.rows[i]
            self.focus = i
            fid = row.get('id')
            state = row.get('state')
            try:
                if row['kind'] == 'switch':
                    if state in ('native', 'disabled'):
                        self.msg = (row.get('hint', ''), False)
                    else:
                        ok, msg = set_feature(fid, state != 'on')
                        self.msg = (msg, not ok) if msg else None
                else:
                    ok, msg, after = run_feature(fid)
                    self.msg = (msg, not ok) if msg else None
                    if ok and after:
                        return ('after', after)
            except Exception:
                _log_exc('activate ' + _text(fid))
                self.msg = ('Не получилось: ошибка записана в nl_overlay.log.', True)
            self.refresh()
            return None

        # --- геометрия (в координатах игры)

        def layout(self, width, height):
            # Размер меню считаем в пикселях экрана, а не игры: иначе игра
            # 1920x1080 в окне 1366x768 дала бы текст высотой 13 пикселей.
            try:
                pw_, ph_ = renpy.exports.get_physical_size()
                f = min(pw_ / float(width), ph_ / float(height))
            except Exception:
                f = 1.0
            if not f or f <= 0:
                f = 1.0
            f = round(f, 3)
            key = (width, height, len(self.rows), f)
            if self.geo is not None and self.geo['key'] == key:
                return self.geo
            units = 72 + 116
            for r in self.rows:
                units += 40 if r['kind'] == 'section' else 48
            s = max(height * f / 1080.0, 0.8) / f      # на экране - не мельче 0.8
            s = min(s, height / float(units + 8))

            def u(n):
                return int(round(n * s))

            pw = min(u(460), width)
            x0 = width - pw
            g = {'key': key, 's': s, 'pw': pw, 'x0': x0, 'pad': u(22), 'u': u,
                 'head': u(72), 'rows': [], 'close': (width - u(58), u(14), u(44), u(44))}
            y = g['head']
            for r in self.rows:
                h = u(40) if r['kind'] == 'section' else u(48)
                g['rows'].append((y, h))
                y += h
            g['foot'] = y + u(8)
            self.geo = g
            return g

        def rects(self):
            g = self.geo
            if g is None:
                return {}
            out = {'panel': [g['x0'], 0, g['pw'], g['key'][1]], 'close': list(g['close'])}
            for i, r in enumerate(self.rows):
                if r.get('id'):
                    y, h = g['rows'][i]
                    out[r['id']] = [g['x0'], y, g['pw'], h]
            return out

        def hit(self, x, y):
            g = self.geo
            if g is None:
                return None
            cx, cy, cw, ch = g['close']
            if cx <= x < cx + cw and cy <= y < cy + ch:
                return 'x'
            if x < g['x0']:
                return 'out'
            for i, (ry, rh) in enumerate(g['rows']):
                if ry <= y < ry + rh and self.focusable(i):
                    return i
            return None

        # --- рисование

        def solid(self, color):
            d = self.solids.get(color)
            if d is None:
                d = self.solids[color] = Solid(color)
            return d

        def box(self, rv, st, at, x, y, w, h, color):
            if w > 0 and h > 0:
                rv.blit(render(self.solid(color), int(w), int(h), st, at), (int(x), int(y)))

        def text(self, s, size, color, bold=False):
            key = (s, size, color, bold)
            d = self.texts.get(key)
            if d is None:
                props = dict(style='default', substitute=False, size=size, color=color,
                             font=FONT_BOLD if (bold and bold_ok) else FONT,
                             bold=bool(bold and not bold_ok), italic=False, underline=False,
                             strikethrough=False, outlines=[], kerning=0, line_spacing=0,
                             first_indent=0, rest_indent=0, antialias=True, drop_shadow=None,
                             text_align=0.0, justify=False, min_width=0, slow_cps=None)
                try:
                    d = Text(s, **props)
                except Exception:
                    d = Text(s, style='default', substitute=False, size=size, color=color, font=FONT)
                self.texts[key] = d
            return d

        def label(self, rv, st, at, s, size, color, x, y, h=None, bold=False, right=None, wrap=None):
            """Текст в точке (x, y); h - центрировать по высоте строки, right - прижать
            правым краем к этой координате, wrap - ширина для переноса."""
            if not s:
                return 0
            tr = render(self.text(s, size, color, bold), int(wrap or 4000), 4000, st, at)
            tw, th = tr.get_size()
            if right is not None:
                x = right - tw
            if h is not None:
                y = y + (h - th) / 2.0
            rv.blit(tr, (int(x), int(y)))
            return tw

        def render(self, width, height, st, at):
            width, height = int(width), int(height)
            rv = Render(width, height)
            g = self.layout(width, height)
            u = g['u']
            x0, pw, pad = g['x0'], g['pw'], g['pad']
            right = width - pad
            line = max(u(1), 1)

            self.box(rv, st, at, 0, 0, x0, height, C_DIM)
            self.box(rv, st, at, x0, 0, pw, height, C_PANEL)
            self.box(rv, st, at, x0, 0, line, height, C_BORDER)

            # Заголовок: игра, версия движка, крестик.
            self.label(rv, st, at, self.title, u(24), C_ITEM, x0 + pad, u(12), bold=True)
            self.label(rv, st, at, 'Ren\'Py ' + _text(renpy.version_only) + '  ·  NovelLauncher',
                       u(15), C_SECTION, x0 + pad, u(44))
            cx, cy, cw, ch = g['close']
            if self.hover == 'x':
                self.box(rv, st, at, cx, cy, cw, ch, C_HOVER)
            xr = render(self.text('✕', u(20), C_ITEM), 4000, 4000, st, at)
            xw, xh = xr.get_size()
            rv.blit(xr, (int(cx + (cw - xw) / 2.0), int(cy + (ch - xh) / 2.0)))
            self.box(rv, st, at, x0, g['head'] - line, pw, line, C_BORDER)

            for i, row in enumerate(self.rows):
                y, h = g['rows'][i]
                if row['kind'] == 'section':
                    self.label(rv, st, at, row['label'], u(14), C_SECTION, x0 + pad, y + u(8), h=h - u(8))
                    continue
                state = row.get('state')
                dim = state == 'disabled'
                if i == self.focus:
                    self.box(rv, st, at, x0, y, pw, h, C_FOCUS)
                    self.box(rv, st, at, x0, y, u(3), h, C_ACCENT)
                elif i == self.hover:
                    self.box(rv, st, at, x0, y, pw, h, C_HOVER)
                self.label(rv, st, at, row['label'], u(19), C_OFF if dim else C_ITEM, x0 + pad, y, h=h)

                if row['kind'] == 'switch' and state in ('on', 'off'):
                    sw, sh = u(42), u(22)
                    tx, ty = right - sw, y + (h - sh) // 2
                    self.box(rv, st, at, tx, ty, sw, sh, C_ACCENT if state == 'on' else C_TRACK)
                    k = sh - 2 * u(3)
                    kx = tx + sw - u(3) - k if state == 'on' else tx + u(3)
                    self.box(rv, st, at, kx, ty + u(3), k, k, C_KNOB if state == 'on' else C_HINT)
                elif row['kind'] == 'switch' and state == 'native':
                    self.label(rv, st, at, row.get('value', ''), u(15), C_OK, 0, y, h=h, right=right)
                elif row['kind'] == 'action':
                    if state == 'done':
                        self.label(rv, st, at, '✓', u(20), C_OK, 0, y, h=h, right=right)
                    else:
                        # «›», а не «▶»: тот Ren'Py 8 рисует шрифтом эмодзи.
                        glyph = row.get('glyph')
                        self.label(rv, st, at, glyph or '›', u(15) if glyph else u(26),
                                   C_OFF if dim else C_HINT, 0, y - (0 if glyph else u(2)),
                                   h=h, right=right)

            # Подвал: итог действия или подсказка к пункту, ниже - клавиши.
            fy = g['foot']
            self.box(rv, st, at, x0, fy - u(8), pw, line, C_BORDER)
            if self.msg and self.msg[0]:
                note, color = self.msg[0], (C_ERR if self.msg[1] else C_OK)
            elif self.focusable(self.focus):
                note, color = self.rows[self.focus].get('hint', ''), C_HINT
            else:
                note, color = '', C_HINT
            self.label(rv, st, at, note, u(16), color, x0 + pad, fy + u(4), wrap=pw - 2 * pad)
            self.label(rv, st, at, '↑↓ выбор    Enter — нажать    Esc — закрыть',
                       u(14), C_SECTION, x0 + pad, height - u(36))
            try:
                rv.modal = True         # кнопки игры под меню не подсвечиваются
            except Exception:
                pass
            return rv

        # --- ввод: до игры не доходит ничего

        def event(self, ev, x, y, st):
            t = ev.type
            if t == pygame.MOUSEMOTION:
                h = self.hit(x, y)
                h = h if (h == 'x' or self.focusable(h)) else None
                if h != self.hover:
                    self.hover = h
                    redraw(self, 0)
                raise Ignore()
            if t == pygame.MOUSEBUTTONDOWN:
                if getattr(ev, 'button', 0) == 1:
                    self.down = self.hit(x, y)
                raise Ignore()
            if t == pygame.MOUSEBUTTONUP:
                b = getattr(ev, 'button', 0)
                if b == 3:
                    return 'close'
                if b == 1:
                    h = self.hit(x, y)
                    down, self.down = self.down, None
                    if h is not None and h == down:
                        if h in ('x', 'out'):
                            return 'close'
                        rv = self.activate(h)
                        if rv is not None:
                            return rv
                raise Ignore()
            if t == pygame.KEYDOWN:
                k = ev.key
                if k == pygame.K_ESCAPE:
                    return 'close'
                if k == pygame.K_UP:
                    self.move(-1)
                elif k == pygame.K_DOWN:
                    self.move(1)
                elif k in (pygame.K_RETURN, pygame.K_KP_ENTER, pygame.K_SPACE):
                    if not getattr(ev, 'repeat', False):
                        rv = self.activate(self.focus)
                        if rv is not None:
                            return rv
                raise Ignore()
            if t == EVENTNAME:
                if not getattr(ev, 'up', False):
                    names = getattr(ev, 'eventnames', None) or []
                    if 'nl_menu' in names or 'game_menu' in names:
                        return 'close'
                    if 'focus_up' in names:
                        self.move(-1)
                    elif 'focus_down' in names:
                        self.move(1)
                    elif 'button_select' in names:
                        rv = self.activate(self.focus)
                        if rv is not None:
                            return rv
                raise Ignore()
            if t in (pygame.KEYUP, pygame.TEXTINPUT, pygame.TEXTEDITING,
                     getattr(pygame, 'MOUSEWHEEL', -1)):
                raise Ignore()
            return None

        def visit(self):
            return []

    S.menu_cls = NLMenu
    return NLMenu
