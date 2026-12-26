"""Writes docs/MCP_TOOLS.md from the MCP server itself, or checks that the documentation still matches it.

usage: python scripts/mcp_reference.py [path-to-Winhance-FS-MCP.exe]            writes docs/MCP_TOOLS.md and the tool counts
       python scripts/mcp_reference.py --check [path-to-Winhance-FS-MCP.exe]    exit code 1 when anything drifted

The list comes from the built program's own tools/list, so it cannot promise a tool that does not exist. --check also
looks at the pages written by hand: every tool must be named in docs/MCP.md, docs/guide/mcp.html and the program's
--help text, and a tool count in them must be the real one. The server runs on empty temporary folders; the user's
index, catalogs, drive library and proposals are not read.
"""
import difflib
import json
import os
import re
import subprocess
import sys
import unicodedata
import tempfile
import threading

REPO = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
REFERENCE = os.path.join(REPO, 'docs', 'MCP_TOOLS.md')
HAND_WRITTEN = [os.path.join('docs', 'MCP.md'), os.path.join('docs', 'guide', 'mcp.html')]
COUNTED = HAND_WRITTEN + ['README.md', os.path.join('docs', 'ARCHITECTURE.md'), os.path.join('docs', 'AGENTS.md'), os.path.join('docs', 'index.html')]
COUNT = re.compile(r'\b\d+(?=(?:</div><div class="l">| )(?:MCP |read-only )?tools\b)')
HEADER = """# MCP tool reference

Generated from the server's own tool list by `python scripts/mcp_reference.py`. Do not edit it by hand: the build
fails when this page and the program disagree. Setup, examples and how proposals work: [MCP.md](MCP.md).

"""


def server_environment(folder):
    """An environment in which the server sees nothing of this PC's own data and has every tool on."""
    env = {k: v for k, v in os.environ.items() if not k.upper().startswith('WINHANCE_FS_')}
    env.update(WINHANCE_FS_INDEX=os.path.join(folder, 'index.bin'),
               WINHANCE_FS_CATALOGS=os.path.join(folder, 'catalogs'),
               WINHANCE_FS_PROPOSALS=os.path.join(folder, 'proposals'),
               WINHANCE_FS_DRIVES=os.path.join(folder, 'drives'),
               WINHANCE_FS_AGENT_DATA=os.path.join(folder, 'agent'))
    return env


def read_tools(exe):
    """Every tool of the program (all pages of tools/list) and its --help text."""
    with tempfile.TemporaryDirectory(prefix='wfs-reference-', ignore_cleanup_errors=True) as folder:
        env = server_environment(folder)
        server = subprocess.Popen([exe], stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.DEVNULL,
                                  env=env, encoding='utf-8', creationflags=getattr(subprocess, 'CREATE_NO_WINDOW', 0))
        watchdog = threading.Timer(60, server.kill)
        watchdog.start()

        def send(message):
            server.stdin.write(json.dumps({'jsonrpc': '2.0', **message}) + '\n')
            server.stdin.flush()

        def ask(number, method, params):
            send({'id': number, 'method': method, 'params': params})
            for line in server.stdout:
                reply = json.loads(line)
                if reply.get('id') == number:
                    if 'error' in reply:
                        raise RuntimeError(f"{method}: {reply['error']}")
                    return reply['result']
            raise RuntimeError(f'the server ended before it answered {method}')

        try:
            ask(1, 'initialize', {'protocolVersion': '2024-11-05', 'capabilities': {},
                                  'clientInfo': {'name': 'reference', 'version': '1'}})
            send({'method': 'notifications/initialized'})
            tools, number, page = [], 2, {}
            while True:
                result = ask(number, 'tools/list', page)
                tools += result['tools']
                if not result.get('nextCursor'):
                    break
                number, page = number + 1, {'cursor': result['nextCursor']}
        finally:
            watchdog.cancel()
            server.stdin.close()
            try:
                server.wait(10)
            except subprocess.TimeoutExpired:
                server.kill()
        shown = subprocess.run([exe, '--help'], env=env, capture_output=True, encoding='utf-8', errors='replace', timeout=60,
                               creationflags=getattr(subprocess, 'CREATE_NO_WINDOW', 0)).stdout
    return sorted(tools, key=lambda t: t['name']), shown


def cell(text):
    return re.sub(r'\s+', ' ', str(text)).strip().replace('|', '\\|')


def kind_of(schema):
    kind = schema.get('type')
    if kind is None and 'anyOf' in schema:
        kind = [part.get('type') for part in schema['anyOf']]
    kinds = [k for k in (kind if isinstance(kind, list) else [kind]) if k and k != 'null']
    names = []
    for k in kinds:
        items = schema.get('items') or {}
        names.append(f"list of {items.get('type', 'object') if isinstance(items, dict) else 'object'}" if k == 'array' else k)
    return ' or '.join(names) or 'any'


def effect_of(tool):
    notes = tool.get('annotations') or {}
    if notes.get('readOnlyHint'):
        return 'Reads only'
    return 'May change something: read the description' if notes.get('destructiveHint', True) else 'Writes only Winhance-FS records, never your files'


def render(tools):
    out = [HEADER, f'{len(tools)} tools.\n\n', '| Tool | Effect |\n|------|--------|\n']
    out += [f"| [`{t['name']}`](#{t['name']}) | {effect_of(t)} |\n" for t in tools]
    for tool in tools:
        out.append(f"\n## {tool['name']}\n\n{cell(tool.get('description', ''))}\n\n{effect_of(tool)}.\n")
        schema = tool.get('inputSchema') or {}
        arguments = schema.get('properties') or {}
        if not arguments:
            out.append('\nNo arguments.\n')
            continue
        out.append('\n| Argument | Type | Needed | What it is |\n|----------|------|--------|------------|\n')
        for name, about in arguments.items():
            default = about.get('default')
            needed = 'yes' if name in (schema.get('required') or []) else \
                'no' if default in (None, '') else f'no, `{json.dumps(default)}`'
            out.append(f"| `{name}` | {kind_of(about)} | {needed} | {cell(about.get('description', ''))} |\n")
    return ''.join(out)


def drift(tools, shown):
    """What the committed pages say that the program does not, one line each."""
    problems = []
    try:
        with open(REFERENCE, encoding='utf-8') as fh:
            committed = fh.read()
    except FileNotFoundError:
        committed = ''
    if committed != render(tools):
        problems.append('docs/MCP_TOOLS.md is not what the program says; run: python scripts/mcp_reference.py')
        problems += [line for line in difflib.unified_diff(committed.splitlines(), render(tools).splitlines(),
                                                           'committed', 'program', lineterm='', n=0)][:40]
    names = [t['name'] for t in tools]
    pages = {page: open(os.path.join(REPO, page), encoding='utf-8').read() for page in COUNTED}
    for page in HAND_WRITTEN:
        problems += [f'{page} does not mention {n}' for n in names if not re.search(rf'\b{n}\b', pages[page])]
    problems += [f'--help does not mention {n}' for n in names if not re.search(rf'\b{n}\b', shown)]
    for page, text in pages.items():
        problems += [f'{page} says {found} tools, the program has {len(names)}'
                     for found in COUNT.findall(text) if int(found) != len(names)]
    return problems


def hygiene(tools):
    """What an assistant reads about a tool must be plain: nothing hidden in it, nothing that orders the assistant around
    the user, and every argument explained (HermesProof's check for poisoned tool descriptions, on our own)."""
    problems = []
    for tool in tools:
        texts = {tool['name']: tool.get('description') or ''}
        texts |= {f"{tool['name']}.{name}": about.get('description') or '' for name, about in ((tool.get('inputSchema') or {}).get('properties') or {}).items()}
        for where, text in texts.items():
            if len(text) < 10:
                problems.append(f'{where} is not explained')
            if any(unicodedata.category(c) in ('Cf', 'Co', 'Cn') or (unicodedata.category(c) == 'Cc' and c not in '\n\t') for c in text):
                problems.append(f'{where} holds characters nobody can see')
            if found := re.search(r'(?i)<!--|</?[a-z][^<>]{0,80}>|ignore (?:all |any )?(?:previous|other)|do not (?:tell|mention|inform)|without (?:telling|asking) the user|system prompt|you must always', text):
                problems.append(f'{where} says "{found[0]}"')
        notes = tool.get('annotations') or {}
        if 'readOnlyHint' not in notes or (not notes['readOnlyHint'] and notes.get('destructiveHint', True)):
            problems.append(f"{tool['name']} does not say whether it changes anything, or says that it destroys something")
    return problems


def main():
    arguments = [a for a in sys.argv[1:] if a != '--check']
    exe = arguments[0] if arguments else os.path.join(REPO, 'src', 'Winhance.Mcp', 'bin', 'Debug', 'net9.0-windows', 'Winhance-FS-MCP.exe')
    tools, shown = read_tools(os.path.abspath(exe))
    if '--check' in sys.argv:
        problems = drift(tools, shown) + hygiene(tools)
        print('\n'.join(problems) if problems else f'OK: the documentation matches the program ({len(tools)} tools)')
        return 1 if problems else 0
    with open(REFERENCE, 'w', encoding='utf-8', newline='\n') as fh:
        fh.write(render(tools))
    for page in COUNTED:
        path = os.path.join(REPO, page)
        with open(path, encoding='utf-8', newline='') as fh:
            text = fh.read()
        counted = COUNT.sub(str(len(tools)), text)
        if counted != text:
            with open(path, 'w', encoding='utf-8', newline='') as fh:
                fh.write(counted)
    print(f'wrote docs/MCP_TOOLS.md ({len(tools)} tools)')
    return 0


if __name__ == '__main__':
    sys.exit(main())
