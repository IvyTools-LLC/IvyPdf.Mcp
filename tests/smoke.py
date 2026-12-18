"""Protocol smoke test, using only Python's standard library. Build the server first."""
import base64
import json
import pathlib
import queue
import struct
import subprocess
import sys
import tempfile
import threading

sample = pathlib.Path(__file__).resolve().parents[1]
server = pathlib.Path(sys.argv[1]).resolve() if len(sys.argv) > 1 else sample / 'src/bin/Release/net8.0/win-x64/IvyPdf.Mcp.dll'
dotnet = sys.argv[2] if len(sys.argv) > 2 else 'dotnet'
fixture = sample / 'tests/fixtures/example.pdf'

def run(models=None):
    args = [dotnet, str(server), '--root', str(fixture.parent), '--max-documents', '2']
    if models:
        args += ['--models', models]
    with tempfile.TemporaryFile(mode='w+t', encoding='utf-8') as errors:
        process = subprocess.Popen(args, stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=errors, text=True, encoding='utf-8')
        responses = queue.Queue()
        def reader():
            try:
                for line in process.stdout:
                    responses.put(json.loads(line))
            except Exception as error:
                responses.put(error)
            finally:
                responses.put(None)
        threading.Thread(target=reader, daemon=True).start()
        sequence = 0
        def send(message):
            process.stdin.write(json.dumps(message) + '\n')
            process.stdin.flush()
        def request(method, params):
            nonlocal sequence
            sequence += 1
            send(dict(jsonrpc='2.0', id=sequence, method=method, params=params))
            while True:
                value = responses.get(timeout=120)
                if isinstance(value, Exception):
                    raise value
                if value is None:
                    errors.seek(0)
                    raise AssertionError('Server exited: ' + errors.read())
                if value.get('id') == sequence:
                    assert 'error' not in value, value
                    return value['result']
        def call(name, **arguments):
            return request('tools/call', dict(name=name, arguments=arguments))
        def data(name, **arguments):
            result = call(name, **arguments)
            assert not result.get('isError'), result
            return result['structuredContent']
        try:
            init = request('initialize', dict(protocolVersion='2025-11-25', capabilities={}, clientInfo=dict(name='Ivy smoke', version='1')))
            assert init['serverInfo']['name'] == 'IvyPdf'
            send(dict(jsonrpc='2.0', method='notifications/initialized'))
            tools = request('tools/list', {})['tools']
            assert {t['name'] for t in tools} == {'open_pdf','close_pdf','get_text','search','get_structure','list_tables','extract_table','lookup','get_markdown','render_region'}
            opened = data('open_pdf', path='example.pdf')
            doc = opened['documentId']
            assert opened['pageCount'] == 4 and not opened['layoutBuilt']
            text = data('get_text', documentId=doc, pages=[1])
            assert 'Northstar' in text['text'] and '17,400,000' in text['text']
            chunks, offset = [], 0
            while True:
                part = data('get_text', documentId=doc, pages=[1], offset=offset, maxCharacters=79)
                chunks.append(part['text'])
                if part.get('nextOffset') is None:
                    break
                assert part['nextOffset'] > offset
                offset = part['nextOffset']
            assert ''.join(chunks) == text['text']
            found = data('search', documentId=doc, query='Cloud services', pages=[1])
            assert found['total'] > 0 and found['items'][0]['sources']
            assert call('get_text', documentId=doc, pages=[0]).get('isError')
            assert call('open_pdf', path=str(fixture.parent.parent / 'README.pdf')).get('isError')
            image = call('render_region', documentId=doc, page=1, left=0, top=0, right=200, bottom=100, scale=1)
            assert not image.get('isError'), image
            png = base64.b64decode(next(c['data'] for c in image['content'] if c['type'] == 'image'))
            assert png[:8] == b'\x89PNG\r\n\x1a\n' and struct.unpack('>II', png[16:24]) == (200, 100)
            if models:
                assert call('get_structure', documentId=doc).get('isError')
                assert data('get_text', documentId=doc, pages=[1])['text'] == text['text']
            else:
                structure = data('get_structure', documentId=doc, limit=2)
                assert len(structure['items']) == 2 and structure['nextOffset'] == 2
                tables = data('list_tables', documentId=doc)
                assert tables['total'] > 0
                table = tables['items'][0]
                grid = data('extract_table', documentId=doc, tableId=table['tableId'], maxRows=2, maxColumns=1)
                assert len(grid['rows']) == 2 and grid['nextRowOffset'] == 2
                cell = data('lookup', documentId=doc, tableId=table['tableId'], row=1, column=0)
                assert cell['status'] == 'found' and cell['cell']['sources']
                assert data('lookup', documentId=doc, tableId=table['tableId'], row=999999, column=0)['status'] == 'not_found'
                markdown = data('get_markdown', documentId=doc, pages=[1])
                assert 'Northstar' in markdown['text'] and '|' in markdown['text']
            other = data('open_pdf', path='example.pdf')['documentId']
            assert other != doc
            assert call('open_pdf', path='example.pdf').get('isError')
            assert data('close_pdf', documentId=doc)['closed']
            assert not data('close_pdf', documentId=doc)['closed']
            assert call('get_text', documentId=doc).get('isError')
            assert data('get_text', documentId=other, pages=[1])['text'] == text['text']
            data('close_pdf', documentId=other)
            print('PASS:', 'text without models' if models else 'all ten MCP tools', flush=True)
        finally:
            process.stdin.close()
            try:
                process.wait(timeout=15)
            except subprocess.TimeoutExpired:
                process.kill()
                process.wait()

run(str(sample / 'intentionally-missing-models'))
run()
