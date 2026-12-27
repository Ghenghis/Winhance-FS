"""Writes every scene of the README: python docs/assets/readme/build.py [name ...]"""
import glob
import importlib
import os
import sys

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, HERE)

if __name__ == '__main__':
    want = sys.argv[1:]
    for path in sorted(glob.glob(os.path.join(HERE, 'scenes_*.py'))):
        for draw in importlib.import_module(os.path.basename(path)[:-3]).ALL:
            if not want or draw.__name__ in want:
                draw()
                kb = os.path.getsize(os.path.join(HERE, f'{draw.__name__}-dark.svg')) // 1024
                print(f'{draw.__name__} {kb} KB', end='  ')
    print()
