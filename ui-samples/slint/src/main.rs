//! The dashboard's Connections tab, drawn with Slint.
//!
//! This is a sample, not the product: it reads the same one file the egui sample reads, so the two pictures
//! differ only in the toolkit. The window is the dashboard's own size (986x701) and the colours are the ones in
//! src/Bridge.Dashboard/Theme/Dark.xaml, because the question being asked is what the owner would see.

use std::collections::HashMap;

slint::include_modules!();

fn main() -> Result<(), slint::PlatformError> {
    let path = std::env::args().nth(1).unwrap_or_else(|| "data/connections.tsv".to_string());
    let text = std::fs::read_to_string(&path).unwrap_or_else(|error| {
        eprintln!("connections-slint: cannot read {}: {}", path, error);
        std::process::exit(2);
    });
    let mut values: HashMap<String, String> = HashMap::new();
    let mut rows: Vec<(String, String, String, String, String, String)> = Vec::new();
    for line in text.lines() {
        if line.starts_with('#') || line.trim().is_empty() {
            continue;
        }
        let mut parts = line.split('\t');
        let key = parts.next().unwrap_or_default();
        if key.starts_with("row") {
            rows.push((
                parts.next().unwrap_or_default().to_string(),
                parts.next().unwrap_or_default().to_string(),
                parts.next().unwrap_or_default().to_string(),
                parts.next().unwrap_or_default().to_string(),
                parts.next().unwrap_or_default().to_string(),
                parts.next().unwrap_or_default().to_string(),
            ));
        } else {
            values.insert(key.to_string(), parts.next().unwrap_or_default().to_string());
        }
    }
    let get = |key: &str| values.get(key).cloned().unwrap_or_default();

    let app = App::new()?;
    app.set_title_text(get("title").into());
    app.set_pill(get("pill").into());
    app.set_endpoint(get("endpoint").into());
    app.set_heading(get("heading").into());
    app.set_blurb(get("blurb").into());
    app.set_footer(get("footer").into());
    let tabs: Vec<slint::SharedString> = (0..8).map(|index| get(&format!("tab{}", index)).into()).collect();
    app.set_tabs(slint::ModelRc::new(slint::VecModel::from(tabs)));
    let columns: Vec<slint::SharedString> = (0..6).map(|index| get(&format!("col{}", index)).into()).collect();
    app.set_columns(slint::ModelRc::new(slint::VecModel::from(columns)));
    let model: Vec<Row> = rows
        .iter()
        .map(|(a, b, c, d, e, f)| Row {
            time: a.clone().into(),
            client: b.clone().into(),
            kind: c.clone().into(),
            remote: d.clone().into(),
            outcome: e.clone().into(),
            detail: f.clone().into(),
        })
        .collect();
    app.set_rows(slint::ModelRc::new(slint::VecModel::from(model)));
    // A sample, not a program: it draws for a few seconds, long enough for the capture, and exits itself.
    let timer = slint::Timer::default();
    timer.start(slint::TimerMode::SingleShot, std::time::Duration::from_secs(6), || std::process::exit(0));
    app.run()
}
