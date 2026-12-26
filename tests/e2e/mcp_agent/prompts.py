"""HP-09: ready-made workflows as MCP prompts. Every tool a prompt names is one of tools/list, with the arguments that
tool needs; a tool that is off is not named; WINHANCE_FS_AGENT_OFF turns prompts off by name, or all."""
import json
import os
import re

TOOLS = []
PROMPTS = {'start_work', 'before_running_checks', 'file_will_not_save', 'move_project_to_another_drive', 'free_space_safely',
           'check_a_game_build', 'hand_over_to_another_pc'}
CALL = re.compile(r'^\d+\. Call `(\w+)`(?: \(([^)]+)\))?: \S', re.M)
SNAKE = re.compile(r'\b[a-z]+(?:_[a-z]+)+\b')


def _listed(server, method, key):
    return {item['name']: item for item in server.request(method)['result'][key]}


def _text(server, name, **arguments):
    messages = server.request('prompts/get', {'name': name, 'arguments': arguments})['result']['messages']
    return messages[0]['content']['text'] if len(messages) == 1 and messages[0]['role'] == 'user' else ''


def _wrong(text, tools):
    """What a prompt promises that the server does not keep."""
    problems = [] if [int(n) for n in re.findall(r'^(\d+)\. ', text, re.M)] == list(range(1, len(re.findall(r'^\d+\. ', text, re.M)) + 1)) else ['steps are not numbered in order']
    calls = CALL.findall(text)
    if not calls or text.count('Call `') != len(calls):
        problems.append('a step does not say which tool it calls')
    for tool, arguments in calls:
        if tool not in tools:
            problems.append(f'{tool} is not a tool')
        elif {a for a in arguments.split(', ') if a} != set(tools[tool]['inputSchema'].get('required', [])):
            problems.append(f'{tool} needs {tools[tool]["inputSchema"].get("required")}, not {arguments}')
    # Any other name in the text is a value one of the named tools really knows (an operation, a decision...).
    known = json.dumps(list(tools.values()))
    problems += [f'{word} is neither a tool nor a value of one' for word in set(SNAKE.findall(text)) - set(tools) if not re.search(rf'\b{word}\b', known)]
    if 'the user reviews it, approves it' not in text or 'Winhance-FS app' not in text:
        problems.append('the rule that the user approves is missing')
    return problems


def _with(c, env, off):
    server = type(c)({**env, 'WINHANCE_FS_AGENT_OFF': off})
    server.request('initialize', {'protocolVersion': '2025-06-18', 'capabilities': {}, 'clientInfo': {'name': 'prompts', 'version': '1'}})
    server.send({'jsonrpc': '2.0', 'method': 'notifications/initialized'})
    return server


def _close(server):
    server.p.stdin.close()
    server.p.wait(timeout=20)


def run(c, env, check, folder):
    tools, prompts = _listed(c, 'tools/list', 'tools'), _listed(c, 'prompts/list', 'prompts')
    check('prompts/list has the seven workflows', set(prompts) == PROMPTS, sorted(prompts))
    check('every prompt says what it is for, and what it can be told', all(p.get('title') and p.get('description') and p.get('arguments')
          and all(a.get('description') and not a.get('required') for a in p['arguments']) for p in prompts.values()), prompts)
    for name in sorted(prompts):
        text = _text(c, name)
        check(f'{name} names only tools that are there, with what they need', not _wrong(text, tools), _wrong(text, tools))
    text = _text(c, 'move_project_to_another_drive', project='Harbor', destination='the new\nSSD')
    check('a prompt takes over what it is told, on one line', '"Harbor"' in text and '"the new SSD"' in text, text)
    check('a prompt that does not exist is an error', 'error' in c.request('prompts/get', {'name': 'approve_everything'}))

    # A tool the user turned off is not named any more, and a prompt can be turned off itself.
    server = _with(c, env, 'project_brief,evidence_lookup,free_space_safely')
    try:
        tools, prompts = _listed(server, 'tools/list', 'tools'), _listed(server, 'prompts/list', 'prompts')
        check('a prompt can be turned off by name', set(prompts) == PROMPTS - {'free_space_safely'}, sorted(prompts))
        texts = {name: _text(server, name) for name in prompts}
        check('a tool that is off is left out of every prompt', not any('project_brief' in t or 'evidence_lookup' in t for t in texts.values())
              and not any(_wrong(t, tools) for t in texts.values()), {n: _wrong(t, tools) for n, t in texts.items()})
        check('a prompt that is off cannot be asked for', 'error' in server.request('prompts/get', {'name': 'free_space_safely'}))
    finally:
        _close(server)
    server = _with(c, env, 'all')
    try:
        reply = server.request('prompts/list')
        check('all turns every prompt off', not reply.get('result', {}).get('prompts'), reply)
    finally:
        _close(server)
