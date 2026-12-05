; ClipVault installer (Inno Setup 6). Built by build.ps1 -Installer from the publish folder.
; Per-user install, no administrator rights, nothing outside the user profile.
; Saved as UTF-8 with a BOM, for the translated messages below.

#define AppName "ClipVault"
#ifndef AppVersion
  #define AppVersion "1.2.0"
#endif
#define AppExe "ClipVault.exe"
#define PublishDir "..\src\ClipVault.App\bin\publish"

[Setup]
AppId={{8F3C2B1E-6A4D-4E8B-9C21-5D7E0A1B3C4F}
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion}
AppPublisher={#AppName}
DefaultDirName={localappdata}\Programs\{#AppName}
DisableProgramGroupPage=yes
DisableDirPage=yes
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.22000
OutputDir=Output
OutputBaseFilename={#AppName}-Setup-{#AppVersion}
SetupIconFile=..\src\ClipVault.App\Assets\AppIcon.ico
UninstallDisplayIcon={app}\{#AppExe}
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
; The running app is asked to quit in code below; this is only a safety net.
CloseApplications=yes
RestartApplications=no
; Setup follows the Windows display language and asks only when it has no translation for it.
ShowLanguageDialog=auto

[Languages]
; English first: it is what a language not listed here gets.
Name: "en"; MessagesFile: "compiler:Default.isl"
Name: "ar"; MessagesFile: "compiler:Languages\Arabic.isl"
Name: "bg"; MessagesFile: "compiler:Languages\Bulgarian.isl"
Name: "ca"; MessagesFile: "compiler:Languages\Catalan.isl"
Name: "cs"; MessagesFile: "compiler:Languages\Czech.isl"
Name: "da"; MessagesFile: "compiler:Languages\Danish.isl"
Name: "de"; MessagesFile: "compiler:Languages\German.isl"
Name: "es"; MessagesFile: "compiler:Languages\Spanish.isl"
Name: "fi"; MessagesFile: "compiler:Languages\Finnish.isl"
Name: "fr"; MessagesFile: "compiler:Languages\French.isl"
Name: "he"; MessagesFile: "compiler:Languages\Hebrew.isl"
Name: "hu"; MessagesFile: "compiler:Languages\Hungarian.isl"
Name: "it"; MessagesFile: "compiler:Languages\Italian.isl"
Name: "ja"; MessagesFile: "compiler:Languages\Japanese.isl"
Name: "ko"; MessagesFile: "compiler:Languages\Korean.isl"
Name: "nb"; MessagesFile: "compiler:Languages\Norwegian.isl"
Name: "nl"; MessagesFile: "compiler:Languages\Dutch.isl"
Name: "pl"; MessagesFile: "compiler:Languages\Polish.isl"
Name: "ptbr"; MessagesFile: "compiler:Languages\BrazilianPortuguese.isl"
Name: "ptpt"; MessagesFile: "compiler:Languages\Portuguese.isl"
Name: "ru"; MessagesFile: "compiler:Languages\Russian.isl"
Name: "sk"; MessagesFile: "compiler:Languages\Slovak.isl"
Name: "sl"; MessagesFile: "compiler:Languages\Slovenian.isl"
Name: "sv"; MessagesFile: "compiler:Languages\Swedish.isl"
Name: "th"; MessagesFile: "compiler:Languages\Thai.isl"
Name: "tr"; MessagesFile: "compiler:Languages\Turkish.isl"
Name: "uk"; MessagesFile: "compiler:Languages\Ukrainian.isl"

[CustomMessages]
en.DeleteHistory=Delete the encrypted history and its key too?
en.DeleteHistoryWarning=Without these files the history cannot be recovered.
ar.DeleteHistory=هل تريد حذف السجل المشفّر ومفتاحه أيضًا؟
ar.DeleteHistoryWarning=لا يمكن استرجاع السجل من دون هذه الملفات.
bg.DeleteHistory=Да се изтрият ли и шифрованата история и ключът ѝ?
bg.DeleteHistoryWarning=Без тези файлове историята не може да бъде възстановена.
ca.DeleteHistory=Voleu eliminar també l'historial xifrat i la seva clau?
ca.DeleteHistoryWarning=Sense aquests fitxers no es pot recuperar l'historial.
cs.DeleteHistory=Odstranit také šifrovanou historii a její klíč?
cs.DeleteHistoryWarning=Bez těchto souborů nelze historii obnovit.
da.DeleteHistory=Vil du også slette den krypterede historik og dens nøgle?
da.DeleteHistoryWarning=Uden disse filer kan historikken ikke gendannes.
de.DeleteHistory=Auch den verschlüsselten Verlauf und seinen Schlüssel löschen?
de.DeleteHistoryWarning=Ohne diese Dateien lässt sich der Verlauf nicht wiederherstellen.
es.DeleteHistory=¿Eliminar también el historial cifrado y su clave?
es.DeleteHistoryWarning=Sin estos archivos no se puede recuperar el historial.
fi.DeleteHistory=Poistetaanko myös salattu historia ja sen avain?
fi.DeleteHistoryWarning=Ilman näitä tiedostoja historiaa ei voi palauttaa.
fr.DeleteHistory=Supprimer aussi l'historique chiffré et sa clé ?
fr.DeleteHistoryWarning=Sans ces fichiers, l'historique ne peut pas être récupéré.
he.DeleteHistory=למחוק גם את ההיסטוריה המוצפנת ואת המפתח שלה?
he.DeleteHistoryWarning=בלי הקבצים האלה לא ניתן לשחזר את ההיסטוריה.
hu.DeleteHistory=Törli a titkosított előzményeket és a kulcsukat is?
hu.DeleteHistoryWarning=E fájlok nélkül az előzmények nem állíthatók helyre.
it.DeleteHistory=Eliminare anche la cronologia cifrata e la sua chiave?
it.DeleteHistoryWarning=Senza questi file la cronologia non si può recuperare.
ja.DeleteHistory=暗号化された履歴とその鍵も削除しますか?
ja.DeleteHistoryWarning=これらのファイルがないと履歴は復元できません。
ko.DeleteHistory=암호화된 기록과 그 키도 삭제할까요?
ko.DeleteHistoryWarning=이 파일이 없으면 기록을 복구할 수 없습니다.
nb.DeleteHistory=Vil du også slette den krypterte loggen og nøkkelen?
nb.DeleteHistoryWarning=Uten disse filene kan loggen ikke gjenopprettes.
nl.DeleteHistory=Ook de versleutelde geschiedenis en de sleutel verwijderen?
nl.DeleteHistoryWarning=Zonder deze bestanden kan de geschiedenis niet worden hersteld.
pl.DeleteHistory=Usunąć także zaszyfrowaną historię i jej klucz?
pl.DeleteHistoryWarning=Bez tych plików historii nie da się odzyskać.
ptbr.DeleteHistory=Excluir também o histórico criptografado e a chave dele?
ptbr.DeleteHistoryWarning=Sem esses arquivos não é possível recuperar o histórico.
ptpt.DeleteHistory=Eliminar também o histórico encriptado e a respetiva chave?
ptpt.DeleteHistoryWarning=Sem estes ficheiros não é possível recuperar o histórico.
ru.DeleteHistory=Удалить также зашифрованную историю и её ключ?
ru.DeleteHistoryWarning=Без этих файлов историю восстановить нельзя.
sk.DeleteHistory=Odstrániť aj zašifrovanú históriu a jej kľúč?
sk.DeleteHistoryWarning=Bez týchto súborov sa história nedá obnoviť.
sl.DeleteHistory=Želite izbrisati tudi šifrirano zgodovino in njen ključ?
sl.DeleteHistoryWarning=Brez teh datotek zgodovine ni mogoče obnoviti.
sv.DeleteHistory=Vill du även ta bort den krypterade historiken och dess nyckel?
sv.DeleteHistoryWarning=Utan de här filerna går historiken inte att återställa.
th.DeleteHistory=ต้องการลบประวัติที่เข้ารหัสและคีย์ด้วยหรือไม่
th.DeleteHistoryWarning=หากไม่มีไฟล์เหล่านี้จะกู้คืนประวัติไม่ได้
tr.DeleteHistory=Şifreli geçmiş ve anahtarı da silinsin mi?
tr.DeleteHistoryWarning=Bu dosyalar olmadan geçmiş kurtarılamaz.
uk.DeleteHistory=Видалити також зашифровану історію та її ключ?
uk.DeleteHistoryWarning=Без цих файлів історію неможливо відновити.

[Files]
Source: "{#PublishDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\{#AppName}"; Filename: "{app}\{#AppExe}"

[Run]
Filename: "{app}\{#AppExe}"; Description: "{cm:LaunchProgram,{#AppName}}"; Flags: nowait postinstall skipifsilent

[UninstallRun]
; Restores Windows clipboard history and removes the startup entry. Win+V needs no restore: it is taken
; with a keyboard hook that ends with the process.
Filename: "{app}\{#AppExe}"; Parameters: "--cleanup"; Flags: runhidden waituntilterminated; RunOnceId: "ClipVaultCleanup"

[Code]
procedure QuitRunningApp(const Exe: String);
var
  Code: Integer;
begin
  if FileExists(Exe) then
    Exec(Exe, '--quit', '', SW_HIDE, ewWaitUntilTerminated, Code);
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  QuitRunningApp(ExpandConstant('{app}\{#AppExe}'));
  Result := '';
end;

function InitializeUninstall(): Boolean;
begin
  QuitRunningApp(ExpandConstant('{app}\{#AppExe}'));
  Result := True;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if (CurUninstallStep = usPostUninstall) and not UninstallSilent then
    if MsgBox(CustomMessage('DeleteHistory') + #13#10 + CustomMessage('DeleteHistoryWarning'),
              mbConfirmation, MB_YESNO or MB_DEFBUTTON2) = IDYES then
      DelTree(ExpandConstant('{localappdata}\ClipVault'), True, True, True);
end;
