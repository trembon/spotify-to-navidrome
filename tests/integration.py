"""Exercise the packaged plugin against disposable Lidarr and Navidrome containers."""

import argparse
from contextlib import closing
import functools
import http.server
import html
import json
import os
from pathlib import Path
import shutil
import sqlite3
import ssl
import subprocess
import tempfile
import threading
import time
from urllib.error import HTTPError, URLError
from urllib.parse import parse_qs, urlencode, urlsplit
from urllib.request import Request, urlopen
import uuid
from zipfile import ZipFile


LIDARR = ('docker.io/linuxserver/lidarr:nightly-4.0.0.5236-ls228'
          '@sha256:656a4d008a9a60ba32aba95c85b0fd19a06af8e2680f6748ef693956aa84ae33')
LIDARR_5294 = ('docker.io/linuxserver/lidarr:nightly-4.0.0.5294-ls234'
               '@sha256:b3ba6db370fe5cfc5c96767368084894e4dea1cf092b67bd57d44a9661fa9518')
NAVIDROME = ('docker.io/deluan/navidrome:0.64.2'
             '@sha256:38dc2727bfcfd5ede290f8ada114fc90368146f265ae4701ddddbcbe2a44ee52')
PYTHON = ('docker.io/library/python:3.12-alpine'
          '@sha256:c5ba3deef00c7758561a0f03c26f44f10589263d40e732b8748e0d1f38f6dd89')
REPOSITORY = 'https://github.com/trembon/spotify-to-navidrome'
PASSWORD = 'disposable-integration-test'
ARTISTS = ['Fixture North', 'Fixture South', 'Fixture East']
EXTRA = ['Wham!', 'Magnus Uggla', 'Fixture West', 'Unavailable Artist', 'Native Failure']
TITLES = ['Iron Man', 'Quiet Horizon', 'Open Trail', 'Blue Bridge', 'Rein Me In']
SPOTIFY_TITLES = ['Iron Man - 2012 - Remaster', *TITLES[1:4], 'Rein Me In (with Olivia Dean)']
LISTS = ['A' * 22, 'B' * 22, 'C' * 22]
PLUGIN_FILES = {'Lidarr.Plugin.SpotifyNavidrome.dll', 'Lidarr.Plugin.SpotifyNavidrome.deps.json'}
TRACKS = ['D' * 22, 'E' * 22, 'F' * 22, 'G' * 22, '0MUXBhPUDF8or0kfQ0EHwV']
ARTIST_FOR_TRACK = [0, 0, 1, 2, 0]
SPOTIFY_DUET_ALBUM = 'https://open.spotify.com/album/4gwfCCNRxAB1P62hlDCelM'
DELUXE_RELEASE_ID = '65f5be99-1bf8-42af-a53a-de1f5e3211ea'
DUET_ID = '57ca78f3-12b8-4e59-9e8e-b4b639a9d523'
SOLO_ID = '635a10e6-7e5b-46d2-9109-3cd2d5684640'


def mbid(name):
    return str(uuid.uuid5(uuid.NAMESPACE_OID, name))


def albums_for(artist):
    if artist == 'Wham!':
        return ['Last Christmas', 'Make It Big']
    if artist == 'Magnus Uggla':
        return ['Århundradets jul', 'Other Christmas Album']
    if artist == 'Fixture West':
        return ['West One', 'West Two', 'West Three']
    first = 'People Watching' if artist == ARTISTS[0] else f'{artist} First Album'
    return [first, f'{artist} Second Album']


def artist_resource(artist, include_albums=False):
    resource = dict(id=mbid(artist), artistName=artist, artistAliases=[], oldIds=[], genres=[], images=[], links=[])
    if include_albums:
        resource['albums'] = [album_resource(artist, album) for album in albums_for(artist)]
    return resource


def release_resource(artist, name, titles):
    tracks = [dict(trackName=title, id=mbid(name + title), oldIds=[], artistId=mbid(artist),
                   mediumNumber=1, trackNumber=str(number), trackPosition=number,
                   durationMs=12000, recordingId=mbid(title + ' recording'), oldRecordingIds=[])
              for number, title in enumerate(titles, 1)]
    return dict(id=mbid(name), title=name, status='Official', country=[], label=[], oldIds=[], tracks=tracks,
                media=[dict(name='', position=1, format='Digital Media')])


def album_resource(artist, album, include_release=False):
    data = dict(id=mbid(album), title=album, artistId=mbid(artist), type='Album', secondaryTypes=[],
                releaseStatuses=['Official'], releaseDate='2020-01-01T00:00:00Z', oldIds=[], images=[], links=[], genres=[])
    if album == 'Last Christmas':
        data['type'] = 'Single'
    if include_release:
        data['artists'] = [artist_resource(artist)]
        titles = [album + ' Track']
        if artist == ARTISTS[0] and album == albums_for(artist)[0]:
            alternate = release_resource(artist, album + ' Alternate', [TITLES[4]])
            alternate['tracks'][0]['recordingId'] = DUET_ID
            deluxe = release_resource(artist, album + ' Deluxe', [TITLES[4], TITLES[4]])
            deluxe['id'] = DELUXE_RELEASE_ID
            deluxe['media'].append(dict(name='', position=2, format='Digital Media'))
            deluxe['tracks'][0].update(id=mbid('deluxe solo'), recordingId=SOLO_ID, trackNumber='8', trackPosition=8)
            deluxe['tracks'][1].update(id=mbid('deluxe duet'), recordingId=DUET_ID, mediumNumber=2,
                                       trackNumber='4', trackPosition=4)
            data['releases'] = [release_resource(artist, album, [*titles, TITLES[0]]),
                                alternate, deluxe, release_resource(artist, album + ' Credited', [SPOTIFY_TITLES[4]])]
        else:
            data['releases'] = [release_resource(artist, album, titles)]
    return data


class Fixtures(http.server.BaseHTTPRequestHandler):
    def respond(self, data, status=200):
        is_html = isinstance(data, str)
        payload = (data if is_html else json.dumps(data)).encode()
        self.send_response(status)
        self.send_header('Content-Type', 'text/html' if is_html else 'application/json')
        self.send_header('Content-Length', str(len(payload)))
        self.end_headers()
        self.wfile.write(payload)

    def do_GET(self):
        path = urlsplit(self.path)
        item = path.path.rsplit('/', 1)[-1]
        if path.path.startswith('/embed/playlist/') and item in LISTS:
            if item == LISTS[0] and Path('/fixture/break-spotify').exists():
                self.respond('Temporary Spotify outage', 503)
                return
            index = LISTS.index(item)
            rows = [dict(uri=f'spotify:track:{TRACKS[i]}', title=SPOTIFY_TITLES[i],
                         subtitle=ARTISTS[ARTIST_FOR_TRACK[i]] + (',\u00a0Olivia Dean' if i == 4 else ''), duration=12000)
                    for i in [[1, 4, 0, 0], [2] * 100, [3]][index]]
            if Path('/fixture/resilience').exists():
                if index == 1:
                    rows = rows[:1]
                    for n, (artist, album) in enumerate([(EXTRA[0], 'Last Christmas'), (EXTRA[1], 'Århundradets jul'),
                                                        (EXTRA[2], 'West One'), (EXTRA[2], 'West Two')]):
                        rows.append(dict(uri=f'spotify:track:{n:022}', title=album, subtitle=artist,
                                         albumName=album, duration=12000))
                    if Path('/fixture/second-single').exists():
                        rows[1]['albumName'] = 'Make It Big'
                        rows[1]['title'] = 'Another track'
                        rows[1]['uri'] = 'spotify:track:' + 'Y' * 22
                    if Path('/fixture/native-failure').exists():
                        rows.append(dict(uri='spotify:track:' + 'N' * 22, title='Native', subtitle=EXTRA[4],
                                         albumName=albums_for(EXTRA[4])[0], duration=12000))
                if index == 2:
                    rows.append(dict(uri='spotify:track:' + 'U' * 22, title='Unavailable', subtitle=EXTRA[3], duration=12000))
            entity = dict(uri=f'spotify:playlist:{item}', title=f'Fixture {index}', trackList=rows)
            if index == 1 and Path('/fixture/short-large-playlist').exists():
                entity.update(trackList=rows[:99], totalCount=282)
            payload = dict(props=dict(pageProps=dict(state=dict(data=dict(entity=entity)))))
            self.respond(f'<script id="__NEXT_DATA__" type="application/json">{json.dumps(payload)}</script>')
        elif path.path == f'/playlist/{LISTS[1]}':
            self.respond('<meta name="music:song_count" content="282">')
        elif path.path == f'/track/{TRACKS[2]}':
            self.respond(f'<meta property="og:description" content="{ARTISTS[1]} · {albums_for(ARTISTS[1])[0]} · Song · 2020">'
                         '<meta name="music:album" content="https://open.spotify.com/album/HHHHHHHHHHHHHHHHHHHHHH">')
        elif path.path == f'/track/{TRACKS[4]}':
            self.respond(f'<meta name="music:album" content="{SPOTIFY_DUET_ALBUM}">'
                         '<meta name="music:album:track" content="4">')
        elif path.path == '/ws/2/url':
            query = parse_qs(path.query)
            if query != {'resource': [SPOTIFY_DUET_ALBUM], 'inc': ['release-rels'], 'fmt': ['json']}:
                self.respond({'error': 'Unexpected MusicBrainz request'}, 400)
                return
            with Path('/fixture/musicbrainz-requests').open('a') as calls:
                calls.write(SPOTIFY_DUET_ALBUM + '\n')
            self.respond(dict(resource=SPOTIFY_DUET_ALBUM,
                              relations=[dict(type='free streaming', release=dict(id=DELUXE_RELEASE_ID))]))
        elif path.path == '/metadata/search':
            query = parse_qs(path.query)
            term = query['query'][0]
            with Path('/fixture/searches').open('a', encoding='utf-8') as calls:
                calls.write(json.dumps(query) + '\n')
            if term in ('århundradets jul', 'unavailable artist') and Path('/fixture/outage').exists():
                self.respond({'error': 'Temporary metadata failure'}, 500)
                return
            if query['type'] == ['artist']:
                self.respond([artist_resource(artist) for artist in ARTISTS + EXTRA if artist.lower() == term])
            else:
                self.respond([album_resource(artist, album, include_release=True) for artist in ARTISTS + EXTRA
                              for album in albums_for(artist) if album.lower() == term])
        elif path.path.startswith('/metadata/artist/'):
            if item == mbid(EXTRA[4]) and Path('/fixture/native-failure').exists():
                self.respond({'error': 'Native add failed'}, 500)
                return
            self.respond(next(artist_resource(artist, include_albums=True) for artist in ARTISTS + EXTRA if mbid(artist) == item))
        elif path.path.startswith('/metadata/album/'):
            self.respond(next(album_resource(artist, album, include_release=True) for artist in ARTISTS + EXTRA
                              for album in albums_for(artist) if mbid(album) == item))
        elif path.path.startswith('/metadata/recent/'):
            self.respond(dict(limited=True, items=[]))
        else:
            self.respond({}, 404)

    def do_POST(self):
        if not self.path.startswith('/rest/'):
            self.respond({}, 404)
            return

        body = self.rfile.read(int(self.headers['Content-Length']))
        form = parse_qs(body.decode())
        if self.path == '/rest/search3.view' and TITLES[4].lower() in form['query'][0].lower():
            self.respond({'subsonic-response': {'status': 'ok', 'searchResult3': {}}})
            return

        request = Request('http://navidrome:4533' + self.path, data=body,
                          headers={'Content-Type': self.headers['Content-Type']})
        with urlopen(request, timeout=15) as response:
            self.respond(json.load(response))


def serve_fixtures():
    with http.server.ThreadingHTTPServer(('0.0.0.0', 8090), Fixtures) as metadata:
        threading.Thread(target=metadata.serve_forever, daemon=True).start()
        with http.server.ThreadingHTTPServer(('0.0.0.0', 443), Fixtures) as spotify:
            context = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
            context.load_cert_chain('/fixture/ca.crt', '/fixture/key.pem')
            spotify.socket = context.wrap_socket(spotify.socket, server_side=True)
            spotify.serve_forever()


def docker(*args, capture=False, check=True):
    return subprocess.run(['docker', *args], check=check, encoding='utf-8', errors='replace',
                          capture_output=capture, timeout=180).stdout


def api(base, headers, path, data=None, method=None):
    body = json.dumps(data).encode() if data is not None else None
    request = Request(base + path, data=body, headers={'Content-Type': 'application/json', **headers}, method=method)
    try:
        with urlopen(request, timeout=15) as response:
            raw = response.read()
            return json.loads(raw) if raw else None
    except HTTPError as error:
        raise RuntimeError(f'{request.get_method()} {path}: HTTP {error.code}, {error.read().decode()}') from error


def wait_for(probe, description, seconds=90):
    deadline = time.monotonic() + seconds
    error = None
    while time.monotonic() < deadline:
        try:
            result = probe()
            if result:
                return result
        except (RuntimeError, URLError, ConnectionError, TimeoutError) as exc:
            error = exc
        time.sleep(1)
    raise AssertionError(f'Timed out waiting for {description}: {error}')


def server_url(container, port):
    return 'http://' + docker('port', container, str(port), capture=True).strip().splitlines()[0]


def mount(directory, destination):
    return '--mount', f'type=bind,src={directory},dst={destination}'


def run_integration(work, archive, from_github, compatibility):
    suffix = uuid.uuid4().hex[:10]
    network = 'spotify-navidrome-test-' + suffix
    lidarr, nav, fixture = (network + '-' + service for service in ('lidarr', 'navidrome', 'fixture'))
    lidarr_config, library, media, fixtures, reports = (work / name for name in ('lidarr', 'library', 'media', 'fixtures', 'reports'))
    read_only_reports = work / 'read-only-reports'
    for directory in (lidarr_config, library, media, fixtures, reports, read_only_reports):
        directory.mkdir()
    shutil.copyfile(__file__, fixtures / 'integration.py')
    openssl_config = fixtures / 'openssl.cnf'
    openssl_config.write_text('[req]\ndistinguished_name = dn\n[dn]\n')
    certificate = subprocess.run(['openssl', 'req', '-x509', '-newkey', 'rsa:2048', '-nodes', '-days', '2',
                                  '-config', str(openssl_config), '-keyout', str(fixtures / 'key.pem'),
                                  '-out', str(fixtures / 'ca.crt'), '-subj', '/CN=open.spotify.com',
                                  '-addext', 'subjectAltName=DNS:open.spotify.com,DNS:musicbrainz.org',
                                  '-addext', 'basicConstraints=critical,CA:TRUE'], capture_output=True, text=True)
    if certificate.returncode:
        raise RuntimeError(f'Could not generate the fixture certificate: {certificate.stderr}')
    key = uuid.uuid4().hex
    (lidarr_config / 'config.xml').write_text(f'<Config><ApiKey>{key}</ApiKey><InstanceName>Lidarr test</InstanceName></Config>')
    plugins = lidarr_config / 'plugins' / 'trembon' / 'spotify-to-navidrome'
    if not from_github:
        plugins.mkdir(parents=True)
        with ZipFile(archive) as package:
            assert set(package.namelist()) == PLUGIN_FILES
            package.extractall(plugins)

    docker('network', 'create', network, capture=True)
    try:
        docker('run', '-d', '--name', fixture, '--network', network, '--network-alias', 'open.spotify.com',
               '--network-alias', 'musicbrainz.org', '--network-alias', 'fixture', *mount(fixtures, '/fixture'), PYTHON,
               'python', '/fixture/integration.py', '--serve', capture=True)
        docker('run', '-d', '--name', nav, '--network', network, '--network-alias', 'navidrome', '-p', '127.0.0.1::4533',
               '-e', 'ND_SCANNER_SCHEDULE=0', '-e', 'ND_ENABLEINSIGHTSCOLLECTOR=false', *mount(media, '/music'), NAVIDROME, capture=True)
        ownership = ['-e', f'PUID={os.getuid()}', '-e', f'PGID={os.getgid()}'] if hasattr(os, 'getuid') else []
        docker('run', '-d', '--name', lidarr, '--network', network, '-p', '127.0.0.1::8686', *ownership,
               *mount(lidarr_config, '/config'), *mount(library, '/music'), *mount(fixtures, '/test-certs'), *mount(reports, '/reports'),
               '--mount', f'type=bind,src={read_only_reports},dst=/reports-readonly,readonly',
               LIDARR_5294 if compatibility else LIDARR, capture=True)

        lid = functools.partial(api, server_url(lidarr, 8686), {'X-Api-Key': key})
        nav_url = server_url(nav, 4533)
        nav_api = functools.partial(api, nav_url, {})

        def provider_schema():
            return next((item for item in lid('/api/v1/importlist/schema')
                         if item.get('implementation') == 'SpotifyNavidromeImportList'), None)

        status = wait_for(lambda: lid('/api/v1/system/status'), 'pinned Lidarr startup')
        assert status['version'] == ('4.0.0.5294' if compatibility else '4.0.0.5236'), status['version']
        if not compatibility:
            assert status['runtimeVersion'] == '10.0.15', status['runtimeVersion']
            assert status['databaseVersion'] == '3.53.4', status['databaseVersion']
        print('Verified Lidarr', status['version'], status['runtimeVersion'], status['databaseVersion'], flush=True)
        docker('exec', lidarr, 'sh', '-c',
               'cp /test-certs/ca.crt /usr/local/share/ca-certificates/spotify-fixture.crt && update-ca-certificates', capture=True)

        if from_github:
            lid('/api/v1/command', dict(name='InstallPlugin', githubUrl=REPOSITORY))
            wait_for(lambda: (plugins / 'Lidarr.Plugin.SpotifyNavidrome.dll').exists(), 'GitHub release download')
        else:
            wait_for(provider_schema, 'plugin registration on cold start')
        docker('restart', lidarr, capture=True)
        lid = functools.partial(api, server_url(lidarr, 8686), {'X-Api-Key': key})

        schema = wait_for(provider_schema, 'plugin registration after restart')
        assert schema['shouldMonitor'] == 'entireArtist', schema['shouldMonitor']
        assert schema['minRefreshInterval'] == '06:00:00', schema['minRefreshInterval']
        assert any(plugin['name'] == 'spotify-to-navidrome' for plugin in lid('/api/v1/system/plugins'))
        report_field = next(field for field in schema['fields'] if field['name'] == 'reportOutputFolder')
        assert report_field['label'] == 'Report Output Folder' and not report_field.get('value'), report_field
        lidarr_url_field = next(field for field in schema['fields'] if field['name'] == 'lidarrWebUrl')
        assert lidarr_url_field['label'] == 'Lidarr Web URL' and not lidarr_url_field.get('value'), lidarr_url_field
        first_100_field = next(field for field in schema['fields'] if field['name'] == 'allowFirst100Tracks')
        assert first_100_field['label'] == 'Allow first 100 tracks of large playlists' and not first_100_field.get('value')
        if from_github and archive is not None:
            with ZipFile(archive) as package:
                for name in PLUGIN_FILES:
                    assert (plugins / name).read_bytes() == package.read(name), f'Installed {name} differs from the tested ZIP'
            print('Verified that Lidarr installed the files from the tested ZIP.', flush=True)
        print('Loaded the plugin and verified the provider defaults.', flush=True)

        config = lid('/api/v1/config/metadataprovider')
        config['metadataSource'] = 'http://fixture:8090/metadata'
        lid('/api/v1/config/metadataprovider', config, 'PUT')
        quality = lid('/api/v1/qualityprofile')[0]['id']
        profile = next(item for item in lid('/api/v1/metadataprofile') if item['name'] == 'Standard')
        metadata = profile['id']
        next(kind for kind in profile['primaryAlbumTypes'] if kind['albumType']['name'] == 'Single')['allowed'] = True
        lid(f'/api/v1/metadataprofile/{metadata}', profile, 'PUT')
        lid('/api/v1/rootfolder', dict(name='Library', path='/music', defaultQualityProfileId=quality,
                                     defaultMetadataProfileId=metadata, defaultTags=[]))

        wait_for(lambda: nav_api('/rest/getOpenSubsonicExtensions?f=json'), 'Navidrome startup')
        admin = nav_api('/auth/createAdmin', dict(username='admin', password=PASSWORD))
        for username in ('sync', 'viewer'):
            api(nav_url, {'X-ND-Authorization': 'Bearer ' + admin['token']}, '/api/user',
                dict(userName=username, name=username, password=PASSWORD, isAdmin=False))

        def subsonic(method, user='sync', **options):
            answer = nav_api('/rest/' + method + '.view?' + urlencode(dict(u=user, p=PASSWORD, v='1.16.1',
                                                                           c='test-fixture', f='json', **options)))['subsonic-response']
            if answer['status'] != 'ok':
                raise RuntimeError(f'Navidrome {method}: {answer.get("error")}')
            return answer

        def write_track(index, path, recording_id=None):
            artist = ARTISTS[ARTIST_FOR_TRACK[index]]
            album = 'Fixture Compilation' if index == 2 else albums_for(artist)[0]
            recording_tag = ['-metadata', f'musicbrainz_trackid={recording_id}'] if recording_id else []
            docker('exec', nav, 'ffmpeg', '-hide_banner', '-loglevel', 'error', '-y', '-f', 'lavfi',
                   '-i', 'anullsrc=r=8000:cl=mono', '-t', '12', '-metadata', f'title={TITLES[index]}',
                   '-metadata', f'artist={artist}', '-metadata', f'album={album}', *recording_tag, path)

        def add_track(index):
            write_track(index, f'/music/{index}.flac')

        def scan_for(*indices):
            subsonic('startScan', 'admin')
            for index in indices:
                title = TITLES[index]
                wait_for(lambda: any(song['title'] == title for song in
                                     subsonic('search3', query=title).get('searchResult3', {}).get('song', [])),
                         'indexed Navidrome fixture ' + title)

        for index in (0, 2, 3):
            add_track(index)
        write_track(4, '/music/solo.flac', SOLO_ID)
        scan_for(3, 4)

        def run_command(name, **params):
            command = lid('/api/v1/command', dict(name=name, **params))
            finished = wait_for(lambda: terminal_command(command['id']), f'Lidarr {name} command')
            assert finished['status'] == 'completed', finished

        def refresh(list_id):
            run_command('ImportListSync', definitionId=list_id)

        def terminal_command(command_id):
            command = lid(f'/api/v1/command/{command_id}')
            return command if command['status'] in ('completed', 'failed', 'aborted') else None

        def update_list(list_id, *, enabled=None, report_folder=None, lidarr_web_url=None):
            path = f'/api/v1/importlist/{list_id}'
            definition = lid(path)
            if enabled is not None:
                definition['enableAutomaticAdd'] = enabled
            if report_folder is not None:
                next(field for field in definition['fields'] if field['name'] == 'reportOutputFolder')['value'] = report_folder
            if lidarr_web_url is not None:
                next(field for field in definition['fields'] if field['name'] == 'lidarrWebUrl')['value'] = lidarr_web_url
            lid(path, definition, 'PUT')

        ids = []
        report_file = reports / 'playlist-status.html'
        for index, mode in enumerate(('entireArtist', 'specificAlbum', 'none')):
            settings = dict(playlists=[LISTS[index], f'https://open.spotify.com/playlist/{LISTS[index]}'],
                            navidromeUrl='http://fixture:8090' if index == 0 else 'http://navidrome:4533', username='sync', password=PASSWORD,
                            reportOutputFolder='/reports/' if index == 1 else '/reports')
            if index == 1:
                settings['warnAboutMissingTracks'] = False
            definition = {**schema, 'name': 'Fixture ' + mode, 'shouldMonitor': mode, 'enableAutomaticAdd': False,
                          'rootFolderPath': '/music', 'qualityProfileId': quality, 'metadataProfileId': metadata,
                          'shouldSearch': False, 'shouldMonitorExisting': index == 1,
                          'fields': [{**field, 'value': settings.get(field['name'], field.get('value'))}
                                     for field in schema['fields']]}
            if index == 1:
                try:
                    lid('/api/v1/importlist/test', definition)
                except RuntimeError as error:
                    assert 'HTTP 400' in str(error) and 'complete public playlist' in str(error), error
                else:
                    raise AssertionError('Accepted 100 of 282 tracks without opting in')
                next(field for field in definition['fields'] if field['name'] == 'allowFirst100Tracks')['value'] = True
            lid('/api/v1/importlist/test', definition)
            if index == 0:
                for url in ('/lidarr', 'ftp://lidarr.example.test', 'https://user:pass@lidarr.example.test',
                            'https://lidarr.example.test?q=1', 'https://lidarr.example.test/#fragment'):
                    invalid = {**definition, 'fields': [
                        {**field, 'value': url} if field['name'] == 'lidarrWebUrl' else field
                        for field in definition['fields']]}
                    try:
                        lid('/api/v1/importlist/test', invalid)
                    except RuntimeError as error:
                        assert 'HTTP 400' in str(error) and 'Lidarr URL' in str(error), error
                    else:
                        raise AssertionError(f'Accepted invalid Lidarr Web URL {url}')
                assert not subsonic('getPlaylists')['playlists'].get('playlist'), 'Test wrote a playlist'
                assert not report_file.exists(), 'Test wrote a playlist report'
            ids.append(lid('/api/v1/importlist', definition)['id'])

        # Lidarr can sync a list automatically when it is saved. Enable the fixtures in order.
        update_list(ids[0], enabled=True)
        refresh(ids[0])
        report = report_file.read_text(encoding='utf-8')
        assert '<strong>Current</strong> · 2/4 found in Navidrome' in report
        assert report.count('<strong>Pending</strong>') == 2
        assert report.count('<tr data-status="found">') == 2
        assert report.count('<details class="playlist"><summary>') == 3
        assert report.index(SPOTIFY_TITLES[1]) < report.index(SPOTIFY_TITLES[0]), 'Track order differs from Spotify'
        assert report.count(SPOTIFY_TITLES[0]) == 2, 'The report dropped a duplicate track'
        for list_id in ids[1:]:
            update_list(list_id, enabled=True)
            refresh(list_id)
        report = report_file.read_text(encoding='utf-8')
        assert report.count('<strong>Current</strong>') == 3
        assert '<th scope="col">Lidarr album</th>' in report
        assert 'Spotify release' not in report and 'Navidrome release' not in report
        assert f'<th scope="row">{TITLES[2]}</th><td>{ARTISTS[1]}</td><td>—</td><td>Found in Navidrome</td>' in report
        assert report.count(f'<th scope="row">{TITLES[2]}</th>') == 100
        assert report.count('First 100 of 282 tracks') == 1
        assert PASSWORD not in report
        assert list(reports.iterdir()) == [report_file]
        print('Verified the shared HTML report, pending playlists, newly added artists, and alternate releases.', flush=True)

        def verify_monitoring():
            artists = {artist['artistName']: artist for artist in lid('/api/v1/artist')}
            if set(artists) != set(ARTISTS):
                return False
            albums = lid('/api/v1/album')
            for index, artist in enumerate(ARTISTS):
                records = {album['title']: album['monitored'] for album in albums if album['artistId'] == artists[artist]['id']}
                if [records.get(title) for title in albums_for(artist)] != [[True, True], [True, False], [False, False]][index]:
                    return False
                assert artists[artist]['monitored'] == (index != 2), artists[artist]
            return True

        wait_for(verify_monitoring, 'all three Lidarr monitor modes')
        print('Verified artist and album monitoring in all three modes.', flush=True)

        large_playlist = next(item for item in subsonic('getPlaylists')['playlists']['playlist']
                              if item['name'] == '[Spotify] Fixture 1')
        assert '100/100 tracks available' in large_playlist['comment'] and 'First 100 of 282 tracks' in large_playlist['comment']
        large_entries = subsonic('getPlaylist', id=large_playlist['id'])['playlist']['entry']
        assert [song['title'] for song in large_entries] == [TITLES[2]] * 100

        short_embed = fixtures / 'short-large-playlist'
        short_embed.touch()
        refresh(ids[1])
        report = report_file.read_text(encoding='utf-8')
        assert '<strong>Stale</strong> · 100/100 found in Navidrome' in report
        assert report.count(f'<th scope="row">{TITLES[2]}</th>') == 100 and 'First 100 of 282 tracks' in report
        assert subsonic('getPlaylist', id=large_playlist['id'])['playlist']['entry'] == large_entries
        short_embed.unlink()
        refresh(ids[1])
        assert report_file.read_text(encoding='utf-8').count('<strong>Current</strong>') == 3
        print('Verified the opt-in 100-track limit and retention after an incomplete Spotify response.', flush=True)

        def alternate_release_tracks():
            album = next(album for album in lid('/api/v1/album') if album['title'] == albums_for(ARTISTS[0])[0])
            release = next((release for release in album['releases']
                            if release['foreignReleaseId'] == mbid(album['title'] + ' Alternate')), None)
            if release is None:
                return None
            assert not release['monitored'], release
            tracks = lid(f'/api/v1/track?albumReleaseId={release["id"]}')
            return (release, tracks) if tracks else None

        alternate_release, alternate_tracks = wait_for(alternate_release_tracks, 'Lidarr alternate release track metadata')
        assert [(track['title'], track['trackFileId']) for track in alternate_tracks] == [(TITLES[4], 0)], alternate_tracks
        north = next(artist for artist in lid('/api/v1/artist') if artist['artistName'] == ARTISTS[0])
        assert all(track['title'] not in (TITLES[1], TITLES[4])
                   for track in lid(f'/api/v1/track?artistId={north["id"]}'))
        refresh(ids[0])
        report = report_file.read_text(encoding='utf-8')
        assert f'<tr data-status="missing-lidarr"><td>1</td><th scope="row">{TITLES[1]}</th>' in report
        alternate_album = albums_for(ARTISTS[0])[0]
        alternate_label = alternate_album
        alternate_row = f'<td>2</td><th scope="row">{SPOTIFY_TITLES[4]}</th><td>{ARTISTS[0]}, Olivia Dean</td>'
        album_list = '<td><ul class="lidarr-albums"><li>'
        no_file_status = 'Cataloged in Lidarr · No file imported · No Navidrome match'
        assert f'<tr data-status="missing">{alternate_row}{album_list}{alternate_label}</li></ul></td><td>{no_file_status}</td>' in report

        lidarr_web_url = 'https://lidarr.example.test/tools/lidarr'
        alternate_link = f'<a href="{lidarr_web_url}/album/{mbid(alternate_album)}">{alternate_label}</a>'
        update_list(ids[0], lidarr_web_url=lidarr_web_url)
        refresh(ids[0])
        report = report_file.read_text(encoding='utf-8')
        assert f'<tr data-status="missing">{alternate_row}{album_list}{alternate_link}</li>' in report
        musicbrainz_requests = fixtures / 'musicbrainz-requests'
        assert not musicbrainz_requests.exists(), 'Catalog-only tracks should not contact MusicBrainz'
        print('Verified Lidarr catalog absence and the album link for an alternate release with no imported file.', flush=True)

        playlist = next(item for item in subsonic('getPlaylists', 'viewer')['playlists']['playlist']
                        if item['name'] == '[Spotify] Fixture 0')
        playlist_id = playlist['id']
        assert playlist['public'] and '2/4' in playlist['comment'], playlist

        def playlist_entries():
            return subsonic('getPlaylist', 'viewer', id=playlist_id)['playlist']['entry']

        def titles_in_playlist():
            return [song['title'] for song in playlist_entries()]

        assert titles_in_playlist() == [TITLES[0], TITLES[0]]
        health = lambda: lid('/api/v1/health')
        wait_for(lambda: any('2 missing from Navidrome' in row['message'] for row in health()), 'missing-track warning')
        refresh(ids[0])
        assert titles_in_playlist() == [TITLES[0], TITLES[0]]
        assert len(subsonic('getPlaylists')['playlists']['playlist']) == 3

        (fixtures / 'break-spotify').touch()
        refresh(ids[0])
        wait_for(lambda: any('could not refresh' in row['message'] for row in health()), 'Spotify failure in health')
        assert titles_in_playlist() == [TITLES[0], TITLES[0]]
        report = report_file.read_text(encoding='utf-8')
        assert '<strong>Stale</strong> · 2/4 found in Navidrome' in report and 'Spotify refresh failed.' in report
        assert report.count('<strong>Current</strong>') == 2
        assert f'<tr data-status="missing">{alternate_row}{album_list}{alternate_link}</li>' in report
        (fixtures / 'break-spotify').unlink()

        # Import into Lidarr first, keeping the Navidrome library unchanged until its next scan.
        write_track(4, '/tmp/album-lookup.flac', DUET_ID)
        docker('cp', f'{nav}:/tmp/album-lookup.flac', str(fixtures / 'album-lookup.flac'))
        flac = next(item['quality'] for item in lid('/api/v1/qualitydefinition') if item['quality']['name'] == 'FLAC')
        alternate_track = alternate_tracks[0]
        run_command('ManualImport', importMode='copy', files=[
            dict(path='/test-certs/album-lookup.flac', artistId=north['id'], albumId=alternate_track['albumId'],
                 albumReleaseId=alternate_release['id'], trackIds=[alternate_track['id']],
                 quality=dict(quality=flac, revision=dict(version=1)))
        ])
        wait_for(lambda: lid(f'/api/v1/track/{alternate_track["id"]}')['trackFileId'], 'imported track file')
        refresh(ids[0])
        report = report_file.read_text(encoding='utf-8')
        assert f'<tr data-status="lidarr-file">{alternate_row}{album_list}{alternate_link} ' in report
        assert '<td>File in Lidarr · No Navidrome match</td>' in report
        assert musicbrainz_requests.read_text().splitlines() == [SPOTIFY_DUET_ALBUM]

        add_track(1)
        write_track(4, '/music/duet.flac', DUET_ID)
        scan_for(1)
        wait_for(lambda: any(song.get('musicBrainzId') == DUET_ID for song in
                             subsonic('search3', query=TITLES[4]).get('searchResult3', {}).get('song', [])),
                 'indexed Navidrome duet recording')
        refresh(ids[0])
        assert titles_in_playlist() == [TITLES[1], TITLES[4], TITLES[0], TITLES[0]]
        assert playlist_entries()[1]['musicBrainzId'] == DUET_ID, playlist_entries()
        wait_for(lambda: all('Spotify playlists' not in row['message'] for row in health()), 'cleared health warnings')
        report = report_file.read_text(encoding='utf-8')
        assert '<strong>Current</strong> · 4/4 found in Navidrome' in report and '<strong>Stale</strong>' not in report
        assert f'<tr data-status="found">{alternate_row}<td>—</td><td>Found in Navidrome</td>' in report
        assert alternate_link not in report
        assert musicbrainz_requests.read_text().splitlines() == [SPOTIFY_DUET_ALBUM]
        print('Verified the imported duet and selected its recording over the solo with one MusicBrainz request.', flush=True)
        print('Verified visibility to a second user, stable ID, duplicate order, failure retention, and recovery.', flush=True)

        # Age only our disposable lists so the scheduled command fetches all three together.
        (fixtures / 'resilience').touch()
        (fixtures / 'outage').touch()
        # Stop the host before editing the bind-mounted SQLite file (including on Docker Desktop).
        docker('stop', lidarr, capture=True)
        with closing(sqlite3.connect(lidarr_config / 'lidarr.db')) as db, db:
            db.execute('UPDATE ImportListStatus SET LastInfoSync = NULL WHERE ProviderId IN (?,?,?)', ids)
        docker('start', lidarr, capture=True)
        lid = functools.partial(api, server_url(lidarr, 8686), {'X-Api-Key': key})
        wait_for(provider_schema, 'plugin registration before shared command')
        run_command('ImportListSync')

        def monitoring(name):
            artist = next((a for a in lid('/api/v1/artist') if a['artistName'] == name), None)
            if not artist:
                return {}
            return {album['title']: album['monitored'] for album in lid('/api/v1/album?artistId=' + str(artist['id']))}

        def read_report():
            return report_file.read_text(encoding='utf-8')

        wait_for(lambda: 'Lookup failed · Århundradets jul' in html.unescape(read_report()) and
                 read_report().count('data-import="Failed"') == 2, 'isolated artist and album failures')
        assert '1/5 found in Navidrome' in read_report() and '1/2 found in Navidrome' in read_report()
        assert 'Navidrome sync failed.' not in read_report()
        assert 'Shared Lidarr import batch failed' not in read_report()
        wait_for(lambda: monitoring('Wham!') == {'Last Christmas': True, 'Make It Big': False}, 'specific single')
        wait_for(lambda: monitoring('Fixture West') == {'West One': True, 'West Two': True, 'West Three': False},
                 'two requested albums after a failed lookup')
        assert not monitoring('Magnus Uggla') and not monitoring('Unavailable Artist')
        searches = [json.loads(line) for line in (fixtures / 'searches').read_text().splitlines()]
        assert [q['artist'] for q in searches if q['query'] == ['last christmas']] == [['wham!']], searches
        for term in ('århundradets jul', 'unavailable artist'):
            assert sum(q['query'] == [term] for q in searches) == 2, searches
        wait_for(lambda: any('unresolved Lidarr lookups' in row['message'] for row in health()), 'lookup health warning')
        (fixtures / 'outage').unlink()
        refresh(ids[1])
        refresh(ids[2])
        wait_for(lambda: monitoring('Magnus Uggla').get('Århundradets jul') and
                 monitoring('Unavailable Artist').get('Unavailable Artist First Album') is False, 'retry on refresh')
        wait_for(lambda: all('unresolved Lidarr lookups' not in row['message'] for row in health()), 'lookup recovery')
        assert 'data-import="Failed"' not in read_report() and 'data-import="Existing"' in read_report()
        assert monitoring('Wham!') == {'Last Christmas': True, 'Make It Big': False}
        print('Verified shared batch isolation, retry, monitoring, lookup counts and recovery.', flush=True)

        (fixtures / 'second-single').touch()
        refresh(ids[1])
        wait_for(lambda: monitoring('Wham!') == {'Last Christmas': True, 'Make It Big': True},
                 'previously monitored single retained after playlist change')
        (fixtures / 'native-failure').touch()
        command = lid('/api/v1/command', dict(name='ImportListSync', definitionId=ids[1]))
        finished = wait_for(lambda: terminal_command(command['id']), 'native command failure')
        assert finished['status'] == 'failed', finished
        wait_for(lambda: read_report().count('Lidarr list import failed.') == 1, 'failed command in report')
        (fixtures / 'native-failure').unlink()
        refresh(ids[1])
        wait_for(lambda: 'Lidarr list import failed.' not in read_report(), 'cleared command warning')
        print('Verified reporting of a failure during native addition.', flush=True)

        # Background syncs can still replace the writable report while the settings change.
        protected_report = read_only_reports / report_file.name
        previous_report = report_file.read_bytes()
        protected_report.write_bytes(previous_report)
        update_list(ids[0], report_folder='/reports-readonly')
        refresh(ids[0])
        wait_for(lambda: 'Could not write Spotify playlist report to /reports-readonly' in docker('logs', lidarr, capture=True),
                 'read-only report write warning')
        assert protected_report.read_bytes() == previous_report, 'A failed report write modified the previous report'
        print('Verified report write failure logging and preservation on a read-only mount.', flush=True)
    except Exception:
        for name in (lidarr, nav, fixture):
            docker('logs', '--tail', '75', name, check=False)
        raise
    finally:
        docker('rm', '-f', '-v', lidarr, nav, fixture, capture=True, check=False)
        docker('network', 'rm', network, capture=True, check=False)


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--serve', action='store_true')
    parser.add_argument('--lidarr-5294', action='store_true', help='Test against Lidarr 4.0.0.5294.')
    parser.add_argument('--from-github', action='store_true')
    parser.add_argument('--archive', type=Path, help='Install this ZIP locally or compare it with the GitHub install.')
    args = parser.parse_args()
    if not args.from_github and args.archive is None:
        args.archive = Path('.artifacts/Lidarr.Plugin.SpotifyNavidrome.net10.0.zip')
    if args.serve:
        serve_fixtures()
    else:
        # Keep Docker bind mounts in the workspace when running on Windows.
        artifacts = Path('.artifacts').resolve()
        artifacts.mkdir(exist_ok=True)
        with tempfile.TemporaryDirectory(prefix='integration-', dir=artifacts) as work:
            run_integration(Path(work), args.archive, args.from_github, args.lidarr_5294)
