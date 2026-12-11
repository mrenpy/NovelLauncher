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

import sys, os, io, json, time, re, types

VERSION = 2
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
S.vs = {'items': [], 'scanned': 0, 'trunc': False}     # поиск переменных: найденное
S.vjob = None               # идущий поиск (генератор, порция за тик)
S.vjournal = []             # правки переменных: можно вернуть
S.launcher_pid = 0          # PID лаунчера для адресного AllowSetForegroundWindow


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
        if S.vjob is not None:
            _v_tick()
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


def _byte_at(data, index):
    return ord(data[index]) if PY2 else data[index]


def _trim_utf8(data, limit):
    """Обрезает UTF-8 байты не длиннее limit, не разрывая многобайтовый символ."""
    if limit <= 0:
        return b''
    if len(data) <= limit:
        return data
    end = limit
    # Если data[end] — continuation byte (10xxxxxx), отступаем назад до начала символа.
    if end > 0 and (_byte_at(data, end) & 0xC0) == 0x80:
        while end > 0 and (_byte_at(data, end - 1) & 0xC0) == 0x80:
            end -= 1
        if end > 0 and (_byte_at(data, end - 1) & 0x80) != 0:
            end -= 1
    return data[:end]


def _run_item(item):
    kind, payload, done, res, buf, cap = item
    rc, text = -6, ''
    pending = None
    try:
        if kind == 'cmd':
            if isinstance(payload, bytes):
                payload = payload.decode('utf-8', 'replace')
            rc, text = _command(payload)
        else:
            rc, text = -6, 'unsupported command'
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
            data = _trim_utf8(data, cap - 1)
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
    if name == 'companion' and len(parts) >= 2:
        try:
            pid = int(parts[1])
            if pid > 0:
                S.launcher_pid = pid
                return 0, ''
        except Exception:
            pass
        return -6, 'bad pid'
    if name == 'state':
        return 0, json.dumps(_state())
    if name == 'info':
        return 0, _json(_info())
    if name == 'line':
        return 0, _json(_cur_line())
    if name == 'choices':
        return 0, _choices_reply(len(parts) > 1 and parts[1] == 'fx')
    if name == 'vars':
        return _vars_cmd(line.strip()[4:].strip())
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
_DEC_MAX_DEPTH = 8


def _dec(x, depth=0):
    if depth > _DEC_MAX_DEPTH:
        return _MISSING
    if isinstance(x, dict):
        if 't' in x:
            raw = x['t']
            if not isinstance(raw, list):
                return _MISSING
            items = [_dec(i, depth + 1) for i in raw]
            if any(i is _MISSING for i in items):
                return _MISSING
            return tuple(items)
        if 'b' in x:
            val = x['b']
            if not isinstance(val, _text):
                return _MISSING
            return val.encode('utf-8') if PY2 else val
        if 'l' in x:
            try:
                return int(x['l'])
            except Exception:
                return _MISSING
        return _MISSING
    return x


def _replace_file(src, dst):
    """Атомарно заменяет dst файлом src (Windows: os.replace в Py3, MoveFileExW в Py2)."""
    if hasattr(os, 'replace'):
        os.replace(src, dst)
        return
    import ctypes
    k32 = ctypes.WinDLL('kernel32')
    k32.MoveFileExW.restype = ctypes.c_int
    k32.MoveFileExW.argtypes = [ctypes.c_wchar_p, ctypes.c_wchar_p, ctypes.c_uint32]
    # MOVEFILE_REPLACE_EXISTING (0x1) | MOVEFILE_WRITE_THROUGH (0x8)
    if not k32.MoveFileExW(_fs(src), _fs(dst), 0x9):
        raise OSError('MoveFileExW failed')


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
        if not isinstance(data, dict):
            return
        opts = data.get('opts')
        if isinstance(opts, dict):
            for k in S.opts:
                S.opts[k] = bool(opts.get(k, False))
        j = {}
        journal = data.get('journal')
        if isinstance(journal, dict):
            for k, items in journal.items():
                if not isinstance(items, list):
                    continue
                vals = [_dec(i) for i in items]
                vals = [v for v in vals if v is not _MISSING]
                if k == 'flags':
                    vals = [a for a in vals if isinstance(a, _text)
                            and not a.startswith('_') and _GALLERY_FLAG.search(a)]
                j[k] = vals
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
        _replace_file(tmp, path)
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
                # Protocol 4+ (Python 3 / Ren'Py 8) поддерживает dict.get;
                # protocol 2 (Python 2.7 / Ren'Py 7) требует функцию верхнего уровня модуля.
                return (re.match, ('a', '')) if PY2 else (dict.get, ({}, 0))

            def __reduce_ex__(self, protocol):
                if not PY2 and protocol >= 4:
                    return (dict.get, ({}, 0))
                return (re.match, ('a', ''))
        cls = S.console_cls = NLConsole
    return cls


def _console_settle():
    """Убирает нашу правку store._console из журнала отката Ren'Py.

    Открываясь, консоль откатывает игру к началу текущей реплики. Объект консоли,
    созданный на этой же реплике, откат стирал, и игра падала с ошибкой
    "'NoneType' object has no attribute 'interact'". Ren'Py находит изменения,
    сравнивая store со снимком, снятым в начале реплики, - обновляем снимок, и
    наша правка перестаёт быть изменением: её не трогает откат и не видят
    сохранения."""
    try:
        import renpy
        sd = renpy.python.store_dicts.get('store._console')
        if sd is None:
            return
        items = getattr(renpy.python, 'DictItems', None)
        if items is not None:
            sd.old = items(sd)
        else:
            sd.begin()
    except Exception:
        _log_exc('console settle')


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
        _console_settle()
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
        _console_settle()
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
        if not isinstance(a, _text) or a.startswith('_') or not _GALLERY_FLAG.search(a):
            continue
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


# ------------------------------------------------- компаньон (окно лаунчера)
# Данные для окна-компаньона: текущая реплика, варианты выбора с подсказками,
# поиск и правка переменных. Ответ команды ограничен буфером DLL (16 КБ),
# поэтому списки отдаются страницами, а длинные строки обрезаются.

REPLY_MAX = 15000           # байт UTF-8 на один ответ

try:
    _NUM = (int, long, float)           # noqa: F821 (Python 2)
except NameError:
    _NUM = (int, float)

_TAG = re.compile(r'\{[^{}]*\}')


def _t(x, limit=0):
    """Любое значение текстом."""
    if x is None:
        return ''
    if isinstance(x, bytes):
        x = x.decode('utf-8', 'replace')
    elif not isinstance(x, _text):
        try:
            x = _text(x)
        except Exception:
            try:
                x = repr(x)
                if isinstance(x, bytes):
                    x = x.decode('utf-8', 'replace')
            except Exception:
                x = '?'
    if limit and len(x) > limit:
        x = x[:limit - 1] + '…'
    return x


def _json(obj):
    s = json.dumps(obj, ensure_ascii=False, separators=(',', ':'))
    if isinstance(s, bytes):
        s = s.decode('utf-8', 'replace')
    return s


def _size(s):
    return len(s.encode('utf-8'))


def _plain(s):
    """Текст без тегов Ren'Py: {b}, {color=...}, {w} и подобных."""
    s = _t(s).replace('{{', '\x01')
    s = _TAG.sub('', s)
    return s.replace('\x01', '{').strip()


def _menu_node():
    """(контекст, оператор menu), если игра сейчас стоит на выборе. Служебные
    контексты поверх игры (наше меню, меню самой игры) пропускаются."""
    import renpy
    Menu = renpy.ast.Menu
    for ctx in reversed(renpy.game.contexts):
        name = getattr(ctx, 'current', None)
        if name is None:
            continue
        try:
            node = renpy.game.script.lookup(name)
        except Exception:
            continue
        if isinstance(node, Menu):
            return ctx, node
        info = getattr(ctx, 'info', None)
        if not getattr(info, '_menu', False):
            break                       # игровой контекст, и он не на выборе
    return None, None


def _menu_id(node):
    return '%s:%s' % (_t(getattr(node, 'filename', '')), getattr(node, 'linenumber', 0))


def _info():
    import renpy
    ctx, node = _menu_node()
    return {'v': VERSION, 'renpy': _t(renpy.version_only),
            'main_menu': bool(getattr(renpy.store, 'main_menu', False)),
            'overlay': S.menu_open,
            'menu': _menu_id(node) if node is not None else ''}


def _cur_line():
    """Реплика на экране: кто и что говорит (для быстрой заметки)."""
    import renpy
    st = renpy.store
    who = what = ''
    try:
        raw = getattr(st, '_last_say_what', None)
        if raw:
            r = renpy.substitutions.substitute(raw, translate=False)
            what = r[0] if isinstance(r, tuple) else r
            w = getattr(st, '_last_say_who', None)
            if w:
                ch = renpy.ast.eval_who(w)
                name = getattr(ch, 'name', ch)
                if getattr(ch, 'dynamic', False):
                    name = renpy.python.py_eval(name)
                if name is not None and not callable(name):
                    r = renpy.substitutions.substitute(_t(name))
                    who = r[0] if isinstance(r, tuple) else r
    except Exception:
        pass
    if not what:
        # Запасной путь: журнал реплик (в старых версиях реплика попадает в него
        # только после того, как её пролистнули).
        try:
            hist = getattr(st, '_history_list', None)
            if hist:
                who, what = hist[-1].who, hist[-1].what
        except Exception:
            pass
    return {'who': _plain(_t(who, 120)), 'what': _plain(_t(what, 800))}


def _fx_walk(node, stop, out, budget, jumps, seen):
    """Идёт по операторам ветки и складывает в out то, что она меняет: строки
    Python, переходы, вызовы. Реплики и картинки пропускает."""
    import renpy
    ast = renpy.ast
    steps = 0
    while node is not None and node is not stop and steps < 80 and len(out) < budget:
        steps += 1
        if id(node) in seen:
            break
        seen.add(id(node))
        nxt = getattr(node, 'next', None)
        if isinstance(node, ast.Python):
            n = 0
            for ln in _t(getattr(node.code, 'source', '')).splitlines():
                ln = ln.strip()
                if not ln or ln.startswith('#'):
                    continue
                out.append(ln[:140])
                n += 1
                if n >= 4 or len(out) >= budget:
                    break
        elif isinstance(node, ast.Jump):
            out.append('→ ' + _t(node.target, 80))
            if getattr(node, 'expression', False) or jumps <= 0:
                break
            try:
                nxt = renpy.game.script.lookup(node.target)
            except Exception:
                break
            jumps -= 1
            stop = None
        elif isinstance(node, ast.Call):
            out.append('↪ ' + _t(node.label, 80))
        elif isinstance(node, ast.Return):
            out.append('return')
            break
        elif isinstance(node, ast.Menu):
            out.append('… дальше ещё выбор')
            break
        elif isinstance(node, ast.If):
            for cond, blk in node.entries:
                cond = _t(cond, 100)
                out.append('else:' if cond == 'True' else 'if ' + cond + ':')
                sub = []
                if blk:
                    _fx_walk(blk[0], nxt, sub, 3, 0, seen)
                out.extend(['    ' + s for s in sub])
                if len(out) >= budget:
                    break
        node = nxt
    del out[budget:]


def _choices(spoil):
    """Варианты текущего выбора. spoil - добавить подсказки (что меняет вариант)."""
    import renpy
    ctx, node = _menu_node()
    if node is None:
        return {'menu': ''}
    try:
        chosen = renpy.game.persistent._chosen or {}
    except Exception:
        chosen = {}
    used = None
    if getattr(node, 'set', None):
        try:
            used = renpy.python.py_eval(node.set)
        except Exception:
            used = None
    stop = getattr(node, 'next', None)
    items = []
    for label, cond, block in node.items:
        raw = _plain(label)
        shown = raw
        try:
            r = renpy.substitutions.substitute(label)
            shown = _plain(r[0] if isinstance(r, tuple) else r)
        except Exception:
            pass
        it = {'t': shown[:300]}
        if raw != shown:
            it['o'] = raw[:300]
        if block is None:
            it['cap'] = True
            items.append(it)
            continue
        ok = True
        if cond and cond != 'True':
            it['c'] = _t(cond, 200)
            try:
                ok = bool(renpy.python.py_eval(cond))
            except Exception:
                ok = None
        if used is not None:
            try:
                if label in used:
                    ok = False
                    it['used'] = True
            except Exception:
                pass
        it['on'] = ok
        try:
            it['seen'] = (ctx.current, label) in chosen
        except Exception:
            it['seen'] = False
        if spoil:
            fx = []
            try:
                if block:
                    _fx_walk(block[0], stop, fx, 8, 1, set())
            except Exception:
                _log_exc('fx')
            it['fx'] = fx
        items.append(it)
    return {'menu': _menu_id(node), 'items': items}


def _choices_reply(spoil):
    data = _choices(spoil)
    text = _json(data)
    if _size(text) <= REPLY_MAX:
        return text
    for it in data.get('items', []):            # сначала режем подсказки
        if 'fx' in it:
            it['fx'] = [s[:80] for s in it['fx'][:3]]
        it.pop('c', None)
    text = _json(data)
    while _size(text) > REPLY_MAX and data.get('items'):
        data['items'].pop()
        data['more'] = True
        text = _json(data)
    return text


# --- переменные: поиск по значению и по имени, правка, журнал

_V_ENGINE_STORES = frozenset(['store.gui', 'store.audio', 'store.achievement', 'store.build',
                              'store.director', 'store.iap', 'store.layeredimage',
                              'store.updater', 'store.bubble', 'store.icon', 'store.theme',
                              'store.style', 'store.config', 'store.persistent', 'store.im',
                              'store.ui', 'store.anim', 'store.layout', 'store.define',
                              'store.color', 'store.easy', 'store.nvl', 'store.renpy'])
_V_ENGINE_NAMES = frozenset(['persistent', 'config', 'renpy', 'store', 'style', 'preferences',
                             'nvl_list', 'menu', 'adv', 'nvl', 'narrator', 'name_only',
                             'centered', 'vcentered', 'extend', 'main_menu', 'save_name',
                             'mouse_visible', 'suppress_overlay', 'default_transition',
                             'nvl_variant', 'predict_menu', 'predict_say', 'say'])
_V_MAX_NODES = 60000        # сколько значений обходим за один поиск
_V_MAX_FOUND = 20000
_V_CHUNK = 1500             # значений за один тик насоса (50 мс)


def _v_kind(v):
    if isinstance(v, bool):
        return 'b'
    if isinstance(v, float):
        return 'f'
    if isinstance(v, _NUM):
        return 'i'
    if isinstance(v, _text) or (PY2 and isinstance(v, bytes)):
        return 's'
    return None


def _v_show(v, kind):
    """Значение текстом для окна лаунчера."""
    if kind == 'b':
        return 'true' if v else 'false'
    if kind == 'f':
        if v != v or v in (float('inf'), float('-inf')):
            return 'nan'
        r = repr(v)
        return r[:-2] if r.endswith('.0') else r
    if kind == 'i':
        return _t(v)
    return _t(v, 200)


_V_SKIP_MODULES = frozenset([
    'renpy', 'pygame', 'pygame_sdl2', 'builtins', '__builtin__', 'collections', 'datetime',
    'random', 'threading', 're', '_sre', 'json', 'io', 'os', 'sys', 'types', 'functools',
    'itertools', 'decimal', 'fractions', 'ctypes', '_ctypes', 'codecs', 'encodings', 'typing',
    'abc', 'enum', 'weakref', 'copy', 'time', 'logging', 'zipfile', 'socket', 'ssl', 'urllib',
    'http', 'email', 'subprocess', 'future', 'past', 'six', '_nl'])


_V_FORBIDDEN_TYPES = (
    type,
    types.ModuleType,
    types.FunctionType,
    types.MethodType,
    types.BuiltinFunctionType,
    types.BuiltinMethodType,
    types.FrameType,
    types.TracebackType,
    types.CodeType,
)


def _v_is_game_object(v):
    """Объект класса самой игры (а не Ren'Py и не стандартной библиотеки)."""
    try:
        if isinstance(v, _V_FORBIDDEN_TYPES) or callable(v):
            return False
        cls = getattr(v, '__class__', None) or type(v)
        mod = getattr(cls, '__module__', '') or ''
        if mod.split('.')[0] in _V_SKIP_MODULES or mod.startswith('store._'):
            return False
        return isinstance(getattr(v, '__dict__', None), dict)
    except Exception:
        return False


def _v_children(v):
    """Вложенные значения: [(шаг, значение)]; шаг - ('a', поле), ('k', ключ-строка),
    ('n', ключ-число), ('i', номер в списке)."""
    out = []
    try:
        if isinstance(v, dict):
            for k, x in list(v.items())[:2000]:
                if isinstance(k, bool):
                    continue
                if isinstance(k, _text) or (PY2 and isinstance(k, bytes)):
                    out.append((('k', _t(k)), x))
                elif isinstance(k, _NUM) and not isinstance(k, float):
                    out.append((('n', int(k)), x))
        elif isinstance(v, list):
            for i, x in enumerate(v[:500]):
                out.append((('i', i), x))
        elif _v_is_game_object(v):
            for k, x in list(v.__dict__.items())[:500]:
                k = _t(k)
                if not k.startswith('__'):
                    out.append((('a', k), x))
    except Exception:
        pass
    return out


def _v_disp(key):
    """Путь в привычном виде: mc.stats["love"], inventory[2]."""
    s = key[1] if key[0] == 'store' else key[0][6:] + '.' + key[1]
    for kind, k in key[2:]:
        if kind == 'a':
            s += '.' + _t(k)
        elif kind == 'k':
            s += '["' + _t(k) + '"]'
        else:
            s += '[' + _t(k) + ']'
    return s


def _v_roots():
    """Переменные игры верхнего уровня: то, что игра меняла после запуска
    (именно это попадает в сохранения), без служебных имён Ren'Py."""
    import renpy
    out = []
    dicts = renpy.python.store_dicts
    for sname in sorted(dicts.keys(), key=_t):
        st = _t(sname)
        if st != 'store' and (st.startswith('store._') or st in _V_ENGINE_STORES):
            continue
        d = dicts[sname]
        for name in list(getattr(d, 'ever_been_changed', ())):
            n = _t(name)
            if n.startswith('_') or (st == 'store' and n in _V_ENGINE_NAMES):
                continue
            if name in d:
                out.append(((st, n), d[name]))
    return out


def _v_walk():
    """Генератор по всем простым значениям игры: (путь, значение, вид) либо
    None - пора отдать управление игре."""
    count = 0
    seen = set()
    for key, value in _v_roots():
        stack = [(key, value, 0)]
        while stack:
            key, v, depth = stack.pop()
            count += 1
            if count % _V_CHUNK == 0:
                yield None
            if count > _V_MAX_NODES:
                S.vs['trunc'] = True
                return
            kind = _v_kind(v)
            if kind is not None:
                yield (key, v, kind)
            elif depth < 3 and v is not None:
                if id(v) in seen:
                    continue
                kids = _v_children(v)
                if kids:
                    seen.add(id(v))
                    for step, x in kids:
                        stack.append((key + (step,), x, depth + 1))


_V_MAX_PATH_LEN = 6


def _v_check_root(st, name):
    if st != 'store':
        if not st.startswith('store.') or st.startswith('store._') or st in _V_ENGINE_STORES:
            raise ValueError('forbidden store')
    if not name or name.startswith('_') or (st == 'store' and name in _V_ENGINE_NAMES):
        raise ValueError('forbidden root')


def _v_step_get(cont, step):
    kind, k = step
    if kind == 'a':
        k = _t(k)
        if not k or k.startswith('_') or not _v_is_game_object(cont):
            raise ValueError('forbidden attr')
        return getattr(cont, k)
    if kind == 'i':
        if not isinstance(cont, (list, tuple)):
            raise ValueError('not sequence')
        return cont[int(k)]
    if not isinstance(cont, dict):
        raise ValueError('not dict')
    try:
        return cont[k]
    except KeyError:
        if PY2 and isinstance(k, _text):
            return cont[k.encode('utf-8')]
        raise


def _v_step_set(cont, step, value):
    kind, k = step
    if kind == 'a':
        k = _t(k)
        if not k or k.startswith('_') or not _v_is_game_object(cont):
            raise ValueError('forbidden attr')
        setattr(cont, k, value)
    elif kind == 'i':
        if not isinstance(cont, list):
            raise ValueError('not list')
        cont[int(k)] = value
    else:
        if not isinstance(cont, dict):
            raise ValueError('not dict')
        if PY2 and isinstance(k, _text) and k not in cont and k.encode('utf-8') in cont:
            k = k.encode('utf-8')
        cont[k] = value


def _v_key(raw):
    """Путь из JSON: ["store", "mc", ["a", "love"]] -> кортеж."""
    if not isinstance(raw, (list, tuple)) or not (2 <= len(raw) <= _V_MAX_PATH_LEN):
        raise ValueError('path')
    st, name = _t(raw[0]), _t(raw[1])
    _v_check_root(st, name)
    key = [st, name]
    for stp in raw[2:]:
        if not isinstance(stp, (list, tuple)) or len(stp) != 2:
            raise ValueError('path')
        kind = _t(stp[0])
        if kind not in ('a', 'k', 'n', 'i'):
            raise ValueError('path')
        if kind in ('n', 'i'):
            if isinstance(stp[1], bool):
                raise ValueError('path')
            val = int(stp[1])
        else:
            val = _t(stp[1])
            if kind == 'a' and (not val or val.startswith('_')):
                raise ValueError('forbidden attr')
        key.append((kind, val))
    return tuple(key)


def _v_raw(key):
    return [key[0], key[1]] + [[s[0], s[1]] for s in key[2:]]


def _v_locate(key):
    """Путь -> (контейнер, последний шаг). Проверяет безопасность каждого шага."""
    if not isinstance(key, (list, tuple)) or not (2 <= len(key) <= _V_MAX_PATH_LEN):
        raise ValueError('path')
    _v_check_root(key[0], key[1])
    import renpy
    cont, step = renpy.python.store_dicts[key[0]], ('k', key[1])
    for st in key[2:]:
        cont = _v_step_get(cont, step)
        if not (isinstance(cont, (dict, list, tuple)) or _v_is_game_object(cont)):
            raise ValueError('forbidden container')
        if st[0] == 'a' and (not _t(st[1]) or _t(st[1]).startswith('_')):
            raise ValueError('forbidden attr')
        step = st
    return cont, step


def _v_read(key):
    """(нашлось, значение, вид)."""
    try:
        cont, step = _v_locate(key)
        v = _v_step_get(cont, step)
    except Exception:
        return False, None, None
    kind = _v_kind(v)
    return kind is not None, v, kind


def _v_number(text):
    """Число из поля ввода: (значение, знаков после запятой) либо None."""
    s = _t(text).strip().replace(',', '.').replace(' ', '')
    if not s:
        return None
    try:
        if '.' in s or 'e' in s.lower():
            return float(s), len(s.split('.')[1]) if '.' in s and 'e' not in s.lower() else 6
        return int(s), 0
    except Exception:
        return None


def _v_equal(v, kind, num):
    q, digits = num
    if kind == 'i':
        return digits == 0 and v == q
    if kind == 'f':
        if v != v:
            return False
        return abs(v - q) <= 0.5 * 10 ** -digits
    return False


def _v_job_scan(pred):
    """Новый поиск: обходит переменные и оставляет подходящие."""
    vs = S.vs
    found = vs['items']
    for rec in _v_walk():
        if rec is None:
            yield None
            continue
        key, v, kind = rec
        vs['scanned'] += 1
        if pred(key, v, kind):
            found.append([key, v])
            if len(found) >= _V_MAX_FOUND:
                vs['trunc'] = True
                break
    found.sort(key=lambda it: (len(it[0]), _v_disp(it[0]).lower()))


def _v_job_next(test):
    """Отсев: перечитывает найденные значения и оставляет прошедшие проверку."""
    vs = S.vs
    old, keep = vs['items'], []
    for n, it in enumerate(old):
        if n and n % _V_CHUNK == 0:
            yield None
        ok, v, kind = _v_read(it[0])
        if ok and test(it[1], v, kind):
            keep.append([it[0], v])
    vs['items'] = keep


def _v_tick():
    job = S.vjob
    try:
        next(job)
    except StopIteration:
        S.vjob = None
    except Exception:
        S.vjob = None
        _log_exc('vars')


def _v_start(mode, job):
    S.vjob = job
    S.vs['mode'] = mode
    _v_tick()                           # первая порция сразу
    return _v_status()


def _v_status():
    vs = S.vs
    return {'busy': S.vjob is not None, 'n': len(vs['items']), 'scanned': vs['scanned'],
            'trunc': bool(vs.get('trunc')), 'mode': vs.get('mode', '')}


def _v_item(key, v, kind):
    return {'p': _v_disp(key), 'v': _v_show(v, kind), 't': kind, 'k': _v_raw(key)}


def _v_page(start):
    """Страница найденного с текущими значениями."""
    items = S.vs['items']
    out, size, i = [], 0, max(0, int(start))
    while i < len(items) and len(out) < 100:
        key = items[i][0]
        i += 1
        ok, v, kind = _v_read(key)
        if not ok:
            continue
        rec = _v_item(key, v, kind)
        size += _size(_json(rec)) + 1
        if size > REPLY_MAX - 400:
            i -= 1
            break
        out.append(rec)
    res = _v_status()
    res['items'] = out
    res['next'] = i if i < len(items) else -1
    return res


def _v_parse(text, old, kind):
    """Новое значение того же вида, что и старое. (значение, ошибка)."""
    s = _t(text).strip()
    if kind == 'b':
        low = s.lower()
        if low in ('1', 'true', 'yes', 'on', 'да', 'вкл'):
            return True, None
        if low in ('0', 'false', 'no', 'off', 'нет', 'выкл'):
            return False, None
        return None, 'Здесь да или нет: true или false.'
    if kind == 'i':
        num = _v_number(s)
        if num is None:
            return None, 'Здесь нужно число.'
        if isinstance(num[0], float):
            if num[0] != int(num[0]):
                return None, 'Здесь целое число.'
            return int(num[0]), None
        return num[0], None
    if kind == 'f':
        num = _v_number(s)
        if num is None:
            return None, 'Здесь нужно число.'
        return float(num[0]), None
    if PY2 and isinstance(old, bytes):
        return _t(text).encode('utf-8'), None
    return _t(text), None


def _v_write(key, value):
    import renpy
    cont, step = _v_locate(key)
    _v_step_set(cont, step, value)
    try:
        renpy.exports.retain_after_load()
    except Exception:
        pass
    _restart_interaction()


def _v_set(key, text):
    ok, old, kind = _v_read(key)
    if not ok:
        return {'ok': False, 'msg': 'Переменной больше нет.'}
    new, err = _v_parse(text, old, kind)
    if err:
        return {'ok': False, 'msg': err}
    try:
        _v_write(key, new)
    except Exception:
        _log_exc('vset')
        return {'ok': False, 'msg': 'Игра не дала изменить значение.'}
    ok, cur, kind2 = _v_read(key)
    if not ok or cur != new:
        return {'ok': False, 'msg': 'Игра сразу вернула своё значение.'}
    if old != new:
        S.vjournal.append({'key': key, 'old': old, 'new': new})
        del S.vjournal[:-50]
    res = _v_item(key, cur, kind2)
    res['ok'] = True
    return res


def _v_journal():
    out = []
    for n, e in enumerate(S.vjournal):
        out.append({'i': n, 'p': _v_disp(e['key']), 'k': _v_raw(e['key']),
                    'old': _v_show(e['old'], _v_kind(e['old'])),
                    'new': _v_show(e['new'], _v_kind(e['new']))})
    return {'items': out[-30:]}


def _v_undo(n):
    if not 0 <= n < len(S.vjournal):
        return {'ok': False, 'msg': 'Запись не найдена.'}
    e = S.vjournal[n]
    try:
        _v_write(e['key'], e['old'])
    except Exception:
        _log_exc('vundo')
        return {'ok': False, 'msg': 'Не получилось вернуть значение.'}
    del S.vjournal[n]
    return {'ok': True}


def _vars_cmd(arg):
    """Команда vars с JSON-аргументом. Возвращает (код, текст)."""
    try:
        a = json.loads(arg) if arg else {}
    except Exception:
        return -6, 'bad json'
    op = a.get('op')
    if op == 'status':
        return 0, _json(_v_status())
    if op == 'list':
        return 0, _json(_v_page(a.get('from', 0)))
    if op == 'journal':
        return 0, _json(_v_journal())
    if op == 'get':
        out = []
        for raw in (a.get('keys') or [])[:60]:
            try:
                key = _v_key(raw)
                ok, v, kind = _v_read(key)
            except Exception:
                ok = False
            out.append(_v_item(key, v, kind) if ok else None)
        return 0, _json({'items': out})
    if op == 'set':
        try:
            key = _v_key(a.get('key'))
        except Exception:
            return 0, _json({'ok': False, 'msg': 'Неверный путь.'})
        return 0, _json(_v_set(key, a.get('value', '')))
    if op == 'undo':
        return 0, _json(_v_undo(int(a.get('i', -1))))
    if S.vjob is not None:
        return 0, _json(_v_status())            # прошлый поиск ещё идёт
    if op == 'new':
        num = _v_number(a.get('value')) if a.get('value') not in (None, '') else None
        if a.get('value') not in (None, '') and num is None:
            return 0, _json({'err': 'Введите число.'})
        S.vs = {'items': [], 'scanned': 0, 'trunc': False}
        if num is None:
            pred = lambda key, v, kind: kind in ('i', 'f')
        else:
            pred = lambda key, v, kind: _v_equal(v, kind, num)
        return 0, _json(_v_start('value', _v_job_scan(pred)))
    if op == 'name':
        terms = [w for w in re.split(r'[\s|,;]+', _t(a.get('q')).lower()) if w]
        if not terms:
            return 0, _json({'err': 'Введите часть имени.'})
        S.vs = {'items': [], 'scanned': 0, 'trunc': False}

        def pred(key, v, kind):
            d = _v_disp(key).lower()
            for w in terms:
                if w in d:
                    return True
            return False
        return 0, _json(_v_start('name', _v_job_scan(pred)))
    if op == 'next':
        cmp = a.get('cmp', 'eq')
        num = None
        if cmp == 'eq':
            num = _v_number(a.get('value'))
            if num is None:
                return 0, _json({'err': 'Введите число.'})

        def test(old, v, kind):
            if kind not in ('i', 'f'):
                return False
            if cmp == 'eq':
                return _v_equal(v, kind, num)
            if not isinstance(old, _NUM) or isinstance(old, bool):
                return False
            if cmp == 'changed':
                return v != old
            if cmp == 'same':
                return v == old
            if cmp == 'up':
                return v > old
            if cmp == 'down':
                return v < old
            return False
        return 0, _json(_v_start(S.vs.get('mode', 'value'), _v_job_next(test)))
    return -6, 'unknown vars op'


def _launcher_pid(k32):
    """PID процесса лаунчера: из команды companion, Win32-окружения NL_LAUNCHER_PID или os.environ."""
    if S.launcher_pid and S.launcher_pid > 0:
        return int(S.launcher_pid)
    try:
        import ctypes
        k32.GetEnvironmentVariableW.restype = ctypes.c_uint32
        k32.GetEnvironmentVariableW.argtypes = [ctypes.c_wchar_p, ctypes.c_wchar_p, ctypes.c_uint32]
        buf = ctypes.create_unicode_buffer(32)
        n = k32.GetEnvironmentVariableW('NL_LAUNCHER_PID', buf, 32)
        if 0 < n < 32:
            pid = int(buf.value.strip())
            if pid > 0:
                return pid
    except Exception:
        pass
    try:
        raw = os.environ.get('NL_LAUNCHER_PID')
        if raw:
            pid = int(raw.strip())
            if pid > 0:
                return pid
    except Exception:
        pass
    return 0


def _signal_launcher():
    """Просит лаунчер открыть окно-компаньон: взводит событие, которое лаунчер
    создал для этой игры. False - лаунчер не слушает (закрыт или старый)."""
    try:
        import ctypes
        k32 = ctypes.WinDLL('kernel32')
        k32.OpenEventW.restype = ctypes.c_void_p
        k32.OpenEventW.argtypes = [ctypes.c_uint32, ctypes.c_int, ctypes.c_wchar_p]
        k32.SetEvent.argtypes = [ctypes.c_void_p]
        k32.CloseHandle.argtypes = [ctypes.c_void_p]
        h = k32.OpenEventW(0x0002, 0, 'NL.COMPANION.%d' % os.getpid())
        if not h:
            return False
        try:
            # Окно игры сейчас активное, и только оно может разрешить лаунчеру
            # выйти вперёд: передаём PID лаунчера (ASFW_ANY — лишь если PID неизвестен).
            u32 = ctypes.WinDLL('user32')
            u32.AllowSetForegroundWindow.argtypes = [ctypes.c_uint32]
            lpid = _launcher_pid(k32)
            u32.AllowSetForegroundWindow(lpid if lpid > 0 else 0xFFFFFFFF)
        except Exception:
            pass
        ok = bool(k32.SetEvent(h))
        k32.CloseHandle(h)
        return ok
    except Exception:
        _log_exc('signal')
        return False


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
    rows.append({'kind': 'section', 'label': 'ЛАУНЧЕР'})
    rows.append({'id': 'companion', 'kind': 'action', 'label': 'Заметки и подсказки',
                 'state': 'ready', 'glyph': '↗',
                 'hint': 'Окно лаунчера: заметки, прохождение, подсказки к выборам, переменные.'})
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
    if fid == 'companion':
        if not _signal_launcher():
            return False, 'Лаунчер не отвечает: откройте его и запустите игру через него.', None
        return True, '', 'companion'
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
        info = getattr(ctx, 'info', None)       # renpy.context(): там Ren'Py держит _menu
        in_menu = bool(getattr(info, '_menu', False) or getattr(info, '_main_menu', False))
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
C_ACCENT = '#7b55d9'
C_ITEM = '#ffffffe6'
C_SECTION = '#ffffff99'
C_HINT = '#ffffffb3'
C_OFF = '#ffffff66'
C_TRACK = '#ffffff33'
C_OK = '#b7a1f5'
C_ERR = '#ff8a80'
C_KNOB = '#ffffff'

FONT = 'DejaVuSans.ttf'
FONT_BOLD = 'DejaVuSans-Bold.ttf'


def _pick_font(renpy_mod):
    """DejaVuSans.ttf, если он доступен в игре; иначе шрифт по умолчанию самого Ren'Py."""
    try:
        if renpy_mod.exports.loadable(FONT):
            return FONT
    except Exception:
        pass
    fallback = getattr(renpy_mod.config, 'default_font', None)
    if fallback:
        return fallback
    try:
        style_font = getattr(renpy_mod.style.default, 'font', None)
        if style_font:
            return style_font
    except Exception:
        pass
    return FONT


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
    base_font = _pick_font(renpy)
    bold_ok = (base_font == FONT) and renpy.exports.loadable(FONT_BOLD)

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
                             font=FONT_BOLD if (bold and bold_ok) else base_font,
                             bold=bool(bold and not bold_ok), italic=False, underline=False,
                             strikethrough=False, outlines=[], kerning=0, line_spacing=0,
                             first_indent=0, rest_indent=0, antialias=True, drop_shadow=None,
                             text_align=0.0, justify=False, min_width=0, slow_cps=None)
                try:
                    d = Text(s, **props)
                except Exception:
                    d = Text(s, style='default', substitute=False, size=size, color=color, font=base_font)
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
