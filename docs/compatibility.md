# 모아집 1.4.0 형식별 지원 범위와 검증 기록

## 파일이 안 열리거나 한글이 깨질 때

1. **기본 앱 선택창에서 앱 이름이 깨지면** 기존 위치의 실행 파일을 1.4.0으로 교체하세요. 모아집의 **설정 → 등록 갱신 및 전체 설정**을 누른 뒤 Windows 설정을 다시 엽니다. 이번 버전은 EXE에 기록된 제품명과 파일 설명, Windows에 등록한 표시 이름을 모두 **모아집**으로 맞춥니다.
2. **기본 앱 목록에 원하는 확장자가 없으면** 설정의 확장자 칸에 직접 입력하고 **기본 앱 선택**을 누릅니다. `.zip`, `.z01`, `.z02`, `.egg`, `.alz`, `.7z`는 개별 버튼이 있습니다. 현재 기본 앱과 상관없이 쓸 수 있습니다. 모아집은 현재 사용자에게 [Windows 기본 앱 후보를 등록](https://learn.microsoft.com/en-us/windows/desktop/shell/default-programs)합니다. 최종 변경은 사용자가 Windows 선택창에서 확정합니다.
3. **분할 파일에 조각이 없다고 나오면** 표시된 파일을 구해 같은 폴더에 두세요. `자료.z01`과 `자료.z02`만 있고 마지막 `자료.zip`이 없는 경우에는 중앙 디렉터리를 읽을 수 없습니다. 여러 조각을 함께 선택해도 같은 묶음은 한 번만 엽니다.
4. **압축 안의 이름이 깨지면** 목록 위의 **파일명 자동**에서 원래 작성한 환경의 인코딩을 선택합니다. 일본어 ZIP은 Shift-JIS, 구형 한글 ZIP은 CP949부터 시도하세요. 목록에서 확인한 이름을 그대로 풀 때 적용합니다. 다른 압축 파일을 열면 자동으로 돌아갑니다.
5. **미리 보기 본문이 깨지면** 미리 보기의 **자동 감지**를 변경합니다. 파일명과 본문은 서로 다른 문자 인코딩일 수 있습니다. 원본 바이트를 유지한 채 표시만 바꿉니다.

### 어떤 경우에 복원이 가능한가요?

- ZIP에서는 UTF-8 표시와 실제 바이트, Unicode Path 추가 필드의 CRC를 확인합니다. EGG에서는 파일별 문자 코드 정보도 확인합니다. 원본 정보가 부족하면 UTF-8, 한국어 CP949 등으로 읽어 봅니다. 여러 문자표에서 유효한 바이트열은 자동 판별이 틀릴 수 있습니다.
- 파일명 선택기는 자동과 복원을 포함해 21개 항목이 있습니다. 미리 보기는 UTF-16과 UTF-32의 양쪽 바이트 순서도 선택할 수 있습니다. UTF-8·16·32의 BOM을 인식합니다.
- UTF-8을 서유럽 문자표나 CP949로 잘못 읽고 다시 저장한 경우에는 **UTF-8 복원**을 시도하세요. 예를 들어 `한글_ëª¨ì•„ì§‘_📦.txt`를 `한글_모아집_📦.txt`로 읽을 수 있습니다. 이미 `�` 등으로 대체되어 사라진 바이트는 알아낼 수 없습니다. 문자 복원은 선택했을 때만 수행합니다.
- 명령줄도 `l`, `t`, `x`에서 `--encoding=949`, `--encoding=932`, `--encoding=repair`를 받습니다. 문자표 전환의 효과는 형식과 저장된 이름 정보에 따라 달라집니다.
- 한글 암호로 만든 기존 ZIP·EGG·ALZ에서는 같은 문자열이라도 프로그램마다 저장에 쓴 바이트가 다를 수 있습니다. 모아집은 입력한 문자열을 UTF-8과 CP949로 손실 없이 표현할 수 있는 경우를 처리합니다. 파일명이나 본문의 문자표 설정은 암호에 영향을 주지 않습니다. 다른 압축 프로그램에서도 새 ZIP을 열 수 있도록 ZIP 생성 시에는 인쇄 가능한 ASCII 암호를 받습니다. 한글 암호로 새로 압축하려면 7Z를 선택하세요.

## 분할 형식

| 첫 파일과 나머지 조각 | 읽기 | 만들기 |
|---|---|---|
| `자료.z01`, `자료.z02`, …, `자료.zip` | 첫 조각, 중간 조각, 끝의 ZIP 중 어느 것이든 선택 | 새로 압축에서 ZIP과 분할 크기를 고르고 **표준** 선택 |
| `자료.zx01`, …, `자료.zipx` | 지원되는 ZIPX 코덱과 조합 가능 | 지원하지 않음 |
| `자료.zip.001`, `.002`, … | 개별 번호에서 열기 | 새로 압축에서 **번호** 선택 |
| `자료.7z.001`, `자료.moa.001`, … | 개별 번호에서 열기 | 7Z·MOA에서 분할 크기 지정 |
| `자료.vol1.egg`, `자료.vol2.egg`, … | 0으로 채운 번호 및 첫 파일이 `자료.egg`인 묶음 포함 | EGG에서 분할 크기 지정 |
| `자료.alz`, `.a00`, `.a01`, … | ALZ 및 `.arj`로 시작하는 ARJ 구분 | 지원하지 않음 |
| `.rar`와 `.r00` 또는 `.part01.rar`, `.ace`와 `.c00`, `.000001.pea` 등 | 형식별 분할 읽기 | 지원하지 않음 |

[ZIP 표준](https://pkware.cachefly.net/webdocs/casestudies/APPNOTE.TXT)에 따라 디스크 번호와 디스크별 오프셋을 복원합니다. ZIP64, 중앙 디렉터리가 여러 조각에 걸친 경우, 일반 ZIP을 단순히 잘라 놓은 파일을 별도로 처리합니다. 조각을 먼저 하나의 임시 ZIP으로 합칠 필요가 없습니다. 표준 분할 ZIP과 EGG를 만들 때 조각 크기의 최솟값은 64 KiB입니다.

```powershell
.\MoaZip.exe a --z01 -v100m 자료.zip 원본
.\MoaZip.exe a -v100m 자료.egg 원본
.\MoaZip.exe t 자료.z02
.\MoaZip.exe x 자료.vol2.egg -o복원
```

명령줄의 ZIP 생성에서 `--z01`을 빼면 기존과 같이 `.zip.001`로 시작합니다. 분할 크기보다 작은 자료는 조각이 하나만 생길 수 있습니다. Info-ZIP의 `zip -s 0`으로 작은 조각을 합치는 실험에서는 여러 디스크에 걸친 압축 데이터가 일부 정상적으로 병합되지 않았습니다. 모아집으로 직접 열거나 아래에서 확인한 해제기를 사용하세요.

## 형식별 기능

| 계열 | 읽기 및 검사 범위 | 만들기와 제한 |
|---|---|---|
| ZIP · ZIPX | 일반 ZIP, ZIP64, ZipCrypto, WinZip AES-128·192·256, 아래의 ZIPX 검증 조합 | ZIP 저장·Deflate·AES-256. ZIPX의 모든 독점 코덱을 지원하지는 않음 |
| 7Z · MOA | 기존 MOA, 일반 및 솔리드 7Z 등 | 7Z는 AES-256과 파일명 암호화 가능. MOA에는 암호 설정 없음 |
| [EGG](https://github.com/alkegi/docs/blob/master/egg.md) | 저장, Deflate, BZip2, LZMA, AZO, 솔리드, 분할, ZipCrypto, AES-128·256, LEA-128·256 | 저장·Deflate로 단일 또는 분할 생성. 새 EGG 암호 설정, 암호화된 전체 헤더와 파일명은 지원하지 않음 |
| [ALZ](https://github.com/alkegi/docs/blob/master/alz.md) | 저장, Deflate, ALZ 변형 BZip2, 분할 | 읽기 전용 |
| RAR · TAR | RAR 계열 압축, TAR와 TAR의 압축된 변형 | 읽기 전용. 화면의 **TAR까지 풀기**로 안쪽 TAR도 한 번에 풀 수 있음 |
| 단일 스트림 | GZip, BZip2, XZ, LZMA, Lzip, Zstandard, LZ4, Brotli, Unix compress | 읽기 전용. 형식 자체에 체크섬이 없으면 모든 데이터 변조를 감지할 수 없음 |
| ARJ · ARC · BH · [PMA](https://github.com/fragglet/lhasa) | ARJ 저장·1~4, ARC 1~4·8·9, BH 저장·Deflate, PM0~2 | 읽기 전용. 암호화 ARJ·BH 및 그 밖의 압축 방식 제외 |
| [ACE](https://github.com/droe/acefile) | 저장, ACE 1·2, 솔리드·분할, 실행 파일·델타·음성·그림 필터 | 읽기 전용. 암호화 ACE 제외 |
| [PEA](https://peazip.github.io/pea-file-format.html) · [ZPAQ](https://github.com/zpaq/zpaq) | PEA 1.x의 저장·압축·분할, ZPAQ 스트림 및 저널의 최신 상태 | 읽기 전용. 암호화 PEA·ZPAQ 제외 |
| UU · UUE · XXE · AES | 여러 첨부 파일, begin-base64, [AES Crypt](https://www.nuget.org/packages/SharpAESCrypt.dll/1.3.4) v0~2 | 읽기 전용. AES Crypt는 v2 실파일로 검증 |
| ISO · UDF · WIM · ESD | ISO/Joliet, UDF, WIM 저장·XPRESS·LZX·LZMS, 복수 이미지, 솔리드 LZMS ESD | 읽기 전용. 분할 WIM과 다른 솔리드 방식 제외 |
| CHM | [libmspack](https://github.com/kyz/libmspack)으로 내용 추출 | 도움말 스크립트를 실행하지 않음 |
| CAB · AR · DEB · CPIO · XAR · LHA · LZH · RPM | 현재 Windows가 제공하는 읽기 모듈 사용 | 해당 모듈이 제공하는 형식만 표시 |
| JAR · APK · WAR · XPI · EPUB · CBZ · CBR | 내부의 ZIP 또는 RAR 항목 보기와 풀기 | 패키지 설치·실행·전자책 렌더링은 하지 않음 |

새 압축 파일은 ZIP, 7Z, MOA, EGG로 만듭니다. 기존 압축 파일의 직접 수정이나 손상 복구는 지원하지 않습니다. 경로 탈출, 링크와 특수 항목, Windows에서 같은 이름이 되는 중복 경로는 거부할 수 있습니다. Windows용 단일 EXE가 전체 배포본입니다. 관리 코드만 빌드하면 네이티브 코덱이 필요한 일부 기능이 빠집니다.

## 검증 기록

Windows 11 x64 빌드 26300에서 1.4.0을 확인했습니다. 등록한 확장자 수는 분할 번호와 별칭을 각각 세며, 압축 형식의 개수와는 다릅니다.

- **Windows 기본 앱**. 이 환경의 등록 대상 658개에 기존 모아집 1.1의 36개와 설치된 반디집 7.45의 37개 확장자가 모두 포함됐습니다. 여섯 바로가기에서 실제 Windows 선택창의 확장자와 한글 앱 이름을 확인했습니다. 사용자 선택값 13개는 전후에 같았습니다. 다른 Windows 빌드의 화면 구성에 따라 자동 이동이 어려우면 해당 항목을 직접 고를 수 있습니다.
- **형식 대조**. 분할 번호 대표와 별칭을 포함한 서로 다른 62개 확장자로 목록·검사·풀기를 실행했습니다. ZIP 기반 별칭 일부는 같은 ZIP에 다른 확장자를 붙여 시험했습니다. AES Crypt 암호 입력은 같은 압축 엔진을 호출하는 시험 프로그램으로 확인했습니다.
- **분할 ZIP**. Info-ZIP과 반디집의 파일을 서로 다른 조각에서 열어 이름과 SHA-256을 대조했습니다. [Zip4j](https://github.com/srikanth-lingala/zip4j)와 AES 분할 ZIP을 양방향으로 시험했습니다. 4 GiB 경계를 넘는 희소 파일, 1바이트짜리 끝 조각, 가짜 종료 서명이 든 주석, 한글과 이모지, 중간 조각 누락도 검사했습니다.
- **한글 암호**. ZIP·EGG·ALZ에서 영문, CP949 한글, UTF-8 한글과 암호화 방식에 따른 27가지 조합을 대조했습니다. 별도로 AES-128·192·256과 한글 암호 두 인코딩을 조합해 저장·Deflate·BZip2·LZMA 분할 ZIP 24개와 Deflate64·Zstandard·XZ·PPMd ZIPX 24개를 원본과 비교했습니다. ZIPX 표본은 기존 압축 스트림을 [pyzipper](https://github.com/danifus/pyzipper)로 암호화해 구성했습니다.
- **EGG와 ALZ**. [unegg](https://github.com/alkegi/unegg)와 [EggDotNet](https://github.com/akolman/EggDotNet)의 표본에서 조각을 포함한 입력 76개를 확인했습니다. 51개는 무결성 검사, 암호가 걸린 25개는 목록을 확인했습니다. 암호를 아는 20개는 올바른 암호와 틀린 암호로 각각 검사했습니다. 양쪽에서 풀린 56묶음, 221개 파일의 상대 경로와 SHA-256이 반디집의 결과와 같았습니다. 나머지 변형까지 모두 일치했다는 뜻은 아닙니다.
- **100번째 조각**. ZIP과 EGG를 각각 106조각으로 만들고 `.z100`, `.vol100.egg`에서 풀었습니다. 모아집의 결과와 별도로 Zip4j와 반디집의 결과를 원본과 바이트 단위로 대조했습니다.
- **추가 대조**. ACE 19개에서 파일 664개의 해시를 acefile과 비교했습니다. 디스크·Windows 이미지 10개의 파일과 폴더를 원본과 비교했고, Windows CHM 8개에서 996개 파일의 경로와 해시를 chmLib 결과와 대조했습니다. [SharpCompress 표본](https://github.com/adamhathcock/sharpcompress/tree/6dc071ecdd5ad2ae9a5c562e64260a3d590ce66f/tests/TestArchives/Archives) 중 166개 입력에서는 153개 검사 성공, 10개 암호 요청, 2개 링크 차단, 1개 비정상 TAR 거부를 확인했습니다.

### 재현할 수 있는 자동 검사

저장소 루트에서 `python3 build.py --test`를 실행합니다. Windows에서는 `python build.py --test`도 됩니다.

- [엔진](../tests/Program.cs)과 [WPF](../ui-tests/Program.cs)를 관리 코드 앱 및 단일 EXE로 실행합니다. [한글 암호 검사](../tests/PasswordCases.cs)는 정상 파일의 미리 보기와 풀기, 틀린 암호와 인증 오류의 결과 정리를 대조합니다. [등록 검사](../ui-tests/AssociationTests.cs)는 테스트 전용 레지스트리에서 실행합니다.
- [독립적인 표본 생성과 검증](../tests/volume_cases.py)은 ZIP64·EGG·ALZ·문자 코드·추가 형식과 누락·손상·취소 후 정리를 검사합니다. [기존 형식 회귀 검사](../tests/archive_cases.py)도 실행합니다.
- 외부 프로그램과 표본을 사용한 비교, 실제 Windows 설정 화면 확인은 별도 검증입니다. 자동 검사에는 개인 PC의 기본 앱 선택 변경이나 외부 표본 전체 다운로드가 포함되지 않습니다.

성능은 입력에 따라 달라집니다. 같은 1,004개 파일의 ZIP 풀기를 번갈아 3회 재측정한 중앙값은 1.3에서 약 340ms, 1.4 시험 빌드에서 약 344ms였습니다. 이번 검증에서 모든 작업이 10배 빨라지는 결과는 확인되지 않았습니다. 이전 버전의 다른 입력 측정치는 [성능 기록](../benchmarks/1.3.0.md)에 있습니다.
