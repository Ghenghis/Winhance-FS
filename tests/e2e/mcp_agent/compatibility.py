"""An assistant set up for 2.3.2 goes on working: each of its 21 tools is there and takes the same requests
(tools_2_3_2.json is that server's own tools/list)."""
import json
import os

TOOLS = []


def _kinds(schema):
    kind = schema.get('type') or [part.get('type') for part in schema.get('anyOf', [])]
    return set(kind if isinstance(kind, list) else [kind])


def run(c, env, check, folder):
    with open(os.path.join(os.path.dirname(__file__), 'tools_2_3_2.json'), encoding='utf-8') as fh:
        before = json.load(fh)
    now = {t['name']: t for t in c.request('tools/list')['result']['tools']}
    broken = []
    for old in before:
        tool = now.get(old['name'])
        if tool is None:
            broken.append(f"{old['name']} is gone")
            continue
        was, is_ = old['inputSchema'], tool['inputSchema']
        broken += [f"{old['name']} needs {n} now" for n in is_.get('required', []) if n not in was.get('required', [])]
        for name, about in was.get('properties', {}).items():
            new = is_.get('properties', {}).get(name)
            if new is None or not _kinds(about) <= _kinds(new) or about.get('default') != new.get('default'):
                broken.append(f"{old['name']}.{name} was {about}, is {new}")
        if (tool.get('annotations') or {}).get('readOnlyHint') != old['readOnlyHint']:
            broken.append(f"{old['name']} says something else about changing things")
    check('compatibility: the 21 tools of 2.3.2 take the same requests', len(before) == 21 and not broken, broken)
