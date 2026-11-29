#!/usr/bin/env python3
"""证据解析器的最小回归：路径转义、交错返回、跨界拒绝与缺行拒绝。"""
from pathlib import Path
import runpy
import tempfile
import unittest

HERE = Path(__file__).resolve().parent
RUNNER = runpy.run_path(str(HERE / 'run_checks.py'))


def encoded(path):
    return ''.join('\\x' + format(byte, '02x') for byte in str(path).encode('utf-8'))


def line(pid, path, flags='O_RDONLY', fd=3):
    return f'{pid} openat(AT_FDCWD, "{encoded(path)}", {flags}) = {fd}'


class ParserChecks(unittest.TestCase):
    def parse(self, lines):
        with tempfile.TemporaryDirectory(dir=HERE) as temporary:
            trace = Path(temporary) / 'fixture.strace'
            trace.write_text('\n'.join(lines) + '\n', encoding='utf-8')
            return RUNNER['successful_opens'](trace)

    def test_non_ascii_and_syntax_characters(self):
        path = '/夹具/收卡坏副本-"\\) = -1.bin'
        rows = self.parse([line(1, path)])
        self.assertEqual(rows[0]['path'], path)
        self.assertEqual(rows[0]['entry_line'], rows[0]['return_line'])

    def test_two_consecutive_opens_are_not_merged(self):
        fixture = Path('/fixture')
        rows = self.parse([line(1, fixture / 'copy-reads.begin', 'O_WRONLY'),
                           line(2, '/source/a.bin'), line(2, '/source/a.bin'),
                           line(1, fixture / 'copy-reads.end', 'O_WRONLY')])
        self.assertEqual(RUNNER['phase_counts'](rows, fixture, 'copy')['/source/a.bin'], 2)

    def test_unfinished_resumed_matches_thread(self):
        start = line(2, '/source/a.bin').split(') = ')[0]
        rows = self.parse([start + ' <unfinished ...>', line(1, '/other.bin'),
                           '2 <... openat resumed>) = 3'])
        target = next(row for row in rows if row['path'] == '/source/a.bin')
        self.assertEqual((target['entry_line'], target['return_line']), (0, 2))

    def test_boundary_spanning_open_is_invalid(self):
        fixture = Path('/fixture')
        start = line(2, '/source/a.bin').split(') = ')[0]
        rows = self.parse([line(1, fixture / 'copy-reads.begin', 'O_WRONLY'),
                           start + ' <unfinished ...>',
                           line(1, fixture / 'copy-reads.end', 'O_WRONLY'),
                           '2 <... openat resumed>) = 3'])
        with self.assertRaisesRegex(ValueError, '跨越观测边界'):
            RUNNER['phase_counts'](rows, fixture, 'copy')

    def test_missing_resume_is_invalid(self):
        with self.assertRaisesRegex(ValueError, '未配对'):
            self.parse([line(2, '/source/a.bin').split(') = ')[0] + ' <unfinished ...>'])

    def test_missing_marker_is_invalid(self):
        with self.assertRaisesRegex(ValueError, '边界缺失'):
            RUNNER['phase_counts'](self.parse([line(1, '/source/a.bin')]), Path('/fixture'), 'copy')


if __name__ == '__main__':
    unittest.main()
