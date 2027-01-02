//! 아이콘, 매니페스트, 버전 정보를 exe 에 넣음 (MinGW 의 windres 사용)
use std::{env, fs, path::Path, process::Command};

fn main() {
    for f in ["build.rs", "app.manifest", "../app_icon.ico"] { println!("cargo:rerun-if-changed={f}"); }
    let v = env::var("CARGO_PKG_VERSION").unwrap();
    let n = v.replace('.', ",");
    let s = [("FileDescription", "사운드 밸런서"), ("ProductName", "사운드 밸런서"), ("Comments", "말소리가 나면 다른 앱 소리를 줄이고 앱마다 소리 크기를 맞춰 주는 프로그램"),
             ("FileVersion", &v), ("ProductVersion", &v), ("OriginalFilename", "SoundBalancer.exe"), ("InternalName", "SoundBalancer.exe")];
    let values: String = s.iter().map(|(k, v)| format!("      VALUE \"{k}\", \"{v}\\0\"\n")).collect();
    let rc = format!("1 ICON \"../app_icon.ico\"\n1 24 \"app.manifest\"\n1 VERSIONINFO\nFILEVERSION {n},0\nPRODUCTVERSION {n},0\nFILETYPE 1\nBEGIN\n  BLOCK \"StringFileInfo\"\n  BEGIN\n    BLOCK \"041204B0\"\n    BEGIN\n{values}    END\n  END\n  BLOCK \"VarFileInfo\"\n  BEGIN\n    VALUE \"Translation\", 0x412, 1200\n  END\nEND\n");
    let out = env::var("OUT_DIR").unwrap();
    let (rc_path, obj) = (Path::new(&out).join("app.rc"), Path::new(&out).join("default-manifest.o"));
    fs::write(&rc_path, rc).unwrap();
    let ok = Command::new("windres").args(["-c", "65001", "-i"]).arg(&rc_path).arg("-o").arg(&obj).status().expect("windres 가 없습니다 (MinGW 필요)").success();
    assert!(ok, "windres 실패");
    // gcc 가 자동으로 넣는 기본 매니페스트 파일(default-manifest.o) 대신 이것이 들어가게 함 (둘 다 넣으면 겹침)
    println!("cargo:rustc-link-arg-bins=-B{out}");
}
