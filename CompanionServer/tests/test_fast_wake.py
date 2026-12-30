import unittest
from unittest.mock import patch
from types import SimpleNamespace
import queue
import sys
import numpy as np
import voice_io as v


class FastWake(unittest.TestCase):
    def test_capture_preserves_all_samples(self):
        q = queue.Queue()
        data = np.arange(2*v.BLOCK, dtype=np.float32)
        for j in range(0, len(data), v.WAKE_BLOCK):
            q.put(data[j:j+v.WAKE_BLOCK])
        with patch.object(v, "_restart", v.threading.Event()):
            np.testing.assert_array_equal(v._capture_block(q, .1), data[:v.BLOCK])
            np.testing.assert_array_equal(v._capture_block(q, .1), data[v.BLOCK:])
        self.assertTrue(q.empty())

    def test_input_latency_and_fallback(self):
        for fallback in [False, True]:
            calls = []
            class Input:
                device = 0
                latency = .12
                def __init__(self, **options):
                    calls.append(options)
                    if fallback and "latency" in options:
                        raise ValueError("unsupported")
                def __enter__(self):
                    return self
                def __exit__(self, *args):
                    pass
            sd = SimpleNamespace(InputStream=Input, query_devices=lambda *a: {"name":"test"})
            stop = v.threading.Event()
            stop.set()
            with patch.dict(sys.modules, sounddevice=sd), patch.object(v, "_restart", stop), patch.object(v, "_pick_device", return_value=0):
                v._listen(v.DEFAULT_CONFIG, None)
            self.assertEqual(calls[0]['latency'], 'low')
            self.assertEqual(calls[0]['blocksize'], 320)
            self.assertEqual(calls[-1]['blocksize'], 1600 if fallback else 320)
