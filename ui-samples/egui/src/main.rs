//! The dashboard's Connections tab, drawn with egui.
//!
//! The twin of the Slint sample: the same one file of data, the same window size, the same colours from
//! src/Bridge.Dashboard/Theme/Dark.xaml. What is being compared is the toolkit, so nothing else differs.

use std::collections::HashMap;

use eframe::egui;
use egui::{Color32, FontFamily, FontId, RichText, Stroke, Vec2};

const PAGE: Color32 = Color32::from_rgb(0x0B, 0x12, 0x20);
const PANEL: Color32 = Color32::from_rgb(0x11, 0x1C, 0x2E);
const PANEL_BORDER: Color32 = Color32::from_rgb(0x1E, 0x30, 0x50);
const HEADER: Color32 = Color32::from_rgb(0x16, 0x23, 0x3A);
const GRID: Color32 = Color32::from_rgb(0x1A, 0x27, 0x40);
const CYAN: Color32 = Color32::from_rgb(0x22, 0xD3, 0xEE);
const TEXT: Color32 = Color32::from_rgb(0xE7, 0xEE, 0xF9);
const MUTED: Color32 = Color32::from_rgb(0x8F, 0xA3, 0xBF);
const DIM: Color32 = Color32::from_rgb(0x5C, 0x6C, 0x84);
const GREEN: Color32 = Color32::from_rgb(0x34, 0xD3, 0x99);

struct Data {
    values: HashMap<String, String>,
    rows: Vec<[String; 6]>,
}

impl Data {
    fn get(&self, key: &str) -> String {
        self.values.get(key).cloned().unwrap_or_default()
    }
}

fn load(path: &str) -> Data {
    let text = std::fs::read_to_string(path).unwrap_or_else(|error| {
        eprintln!("connections-egui: cannot read {}: {}", path, error);
        std::process::exit(2);
    });
    let mut values = HashMap::new();
    let mut rows = Vec::new();
    for line in text.lines() {
        if line.starts_with('#') || line.trim().is_empty() {
            continue;
        }
        let mut parts = line.split('\t');
        let key = parts.next().unwrap_or_default();
        if key.starts_with("row") {
            let mut cells = [String::new(), String::new(), String::new(), String::new(), String::new(), String::new()];
            for cell in cells.iter_mut() {
                *cell = parts.next().unwrap_or_default().to_string();
            }
            rows.push(cells);
        } else {
            values.insert(key.to_string(), parts.next().unwrap_or_default().to_string());
        }
    }
    Data { values, rows }
}

struct App {
    data: Data,
    started: std::time::Instant,
}

impl eframe::App for App {
    fn update(&mut self, ctx: &egui::Context, _frame: &mut eframe::Frame) {
        let data = &self.data;
        egui::CentralPanel::default()
            .frame(egui::Frame::none().fill(PAGE))
            .show(ctx, |ui| {
                ui.spacing_mut().item_spacing = Vec2::ZERO;

                // The header.
                ui.allocate_ui_with_layout(Vec2::new(ui.available_width(), 58.0), egui::Layout::left_to_right(egui::Align::Center), |ui| {
                    ui.add_space(22.0);
                    ui.label(RichText::new(data.get("title")).size(15.0).strong().color(TEXT));
                    ui.add_space(14.0);
                    let pill = data.get("pill");
                    ui.allocate_ui_with_layout(Vec2::new(120.0, 22.0), egui::Layout::left_to_right(egui::Align::Center), |ui| {
                        egui::Frame::none()
                            .stroke(Stroke::new(1.0, GREEN))
                            .rounding(11.0)
                            .inner_margin(egui::Margin::symmetric(9.0, 3.0))
                            .show(ui, |ui| {
                                ui.label(RichText::new(pill).size(10.0).strong().color(GREEN));
                            });
                    });
                    ui.add_space(14.0);
                    ui.label(RichText::new(data.get("endpoint")).size(11.0).color(MUTED));
                    ui.with_layout(egui::Layout::right_to_left(egui::Align::Center), |ui| {
                        ui.add_space(22.0);
                        button(ui, "Refresh", 78.0);
                        ui.add_space(8.0);
                        button(ui, "Light", 64.0);
                    });
                });

                // The tab strip, with Connections chosen.
                ui.allocate_ui_with_layout(Vec2::new(ui.available_width(), 44.0), egui::Layout::left_to_right(egui::Align::Center), |ui| {
                    ui.add_space(22.0);
                    for index in 0..8 {
                        let active = index == 1;
                        let label = data.get(&format!("tab{}", index));
                        let response = ui.add(
                            egui::Label::new(RichText::new(label).size(12.0).color(if active { CYAN } else { MUTED }))
                                .selectable(false),
                        );
                        if active {
                            let rect = response.rect;
                            ui.painter().rect_filled(
                                egui::Rect::from_min_size(egui::pos2(rect.left(), 44.0 - 2.0), Vec2::new(rect.width(), 2.0)),
                                0.0,
                                CYAN,
                            );
                        }
                        ui.add_space(26.0);
                    }
                });
                let separator = ui.available_rect_before_wrap();
                ui.painter().hline(separator.x_range(), separator.top(), Stroke::new(1.0, HEADER));

                ui.add_space(16.0);
                ui.allocate_ui_with_layout(Vec2::new(ui.available_width(), 16.0), egui::Layout::left_to_right(egui::Align::Center), |ui| {
                    ui.add_space(22.0);
                    ui.label(RichText::new(data.get("heading")).size(11.0).strong().color(TEXT));
                });
                ui.add_space(8.0);
                ui.allocate_ui_with_layout(Vec2::new(ui.available_width(), 32.0), egui::Layout::left_to_right(egui::Align::Min), |ui| {
                    ui.add_space(22.0);
                    ui.add(
                        egui::Label::new(RichText::new(data.get("blurb")).size(11.0).color(MUTED))
                            .wrap_mode(egui::TextWrapMode::Wrap),
                    );
                });

                // The table.
                ui.add_space(10.0);
                let top = ui.cursor().top();
                let screen = ctx.screen_rect();
                let height = (screen.bottom() - 34.0 - top).max(120.0);
                let rect = egui::Rect::from_min_size(egui::pos2(22.0, top), Vec2::new(ui.available_width() - 44.0, height));
                let painter = ui.painter();
                painter.rect_filled(rect, 0.0, PANEL);
                painter.rect_stroke(rect, 0.0, Stroke::new(1.0, PANEL_BORDER));
                let header_rect = egui::Rect::from_min_size(rect.min, Vec2::new(rect.width(), 30.0));
                painter.rect_filled(header_rect, 0.0, HEADER);

                let widths = [150.0, 180.0, 110.0, 130.0, 110.0, rect.width() - 12.0 - 12.0 - 150.0 - 180.0 - 110.0 - 130.0 - 110.0];
                let columns: Vec<String> = (0..6).map(|index| data.get(&format!("col{}", index))).collect();
                let mut y = rect.top() + 30.0;
                let font = FontId::new(10.0, FontFamily::Proportional);
                let cell_font = FontId::new(11.0, FontFamily::Proportional);

                let mut x = rect.left() + 12.0;
                for (index, column) in columns.iter().enumerate() {
                    painter.text(
                        egui::pos2(x, header_rect.center().y),
                        egui::Align2::LEFT_CENTER,
                        column,
                        font.clone(),
                        MUTED,
                    );
                    x += widths[index];
                }
                for row in &data.rows {
                    painter.hline(rect.x_range(), y, Stroke::new(1.0, GRID));
                    let mut x = rect.left() + 12.0;
                    for (index, cell) in row.iter().enumerate() {
                        let color = if index == 4 { GREEN } else { TEXT };
                        let clipped = painter.with_clip_rect(egui::Rect::from_min_size(
                            egui::pos2(x, y),
                            Vec2::new(widths[index] - 8.0, 28.0),
                        ));
                        clipped.text(egui::pos2(x, y + 14.0), egui::Align2::LEFT_CENTER, cell, cell_font.clone(), color);
                        x += widths[index];
                    }
                    y += 28.0;
                }

                // The footer, placed against the window's own bottom edge rather than the cursor's idea of it.
                let footer = data.get("footer");
                ui.painter().text(
                    egui::pos2(screen.right() - 22.0, screen.bottom() - 14.0),
                    egui::Align2::RIGHT_CENTER,
                    footer,
                    FontId::new(10.0, FontFamily::Proportional),
                    DIM,
                );
            });

        // A sample, not a program: it draws itself a few times and closes, so the capture script does not have
        // to kill a window that may not be listening.
        // A sample, not a program: it draws for a few seconds, long enough for the capture, and closes itself so
        // the script never has to kill a window.
        ctx.request_repaint();
        if self.started.elapsed() > std::time::Duration::from_secs(6) {
            ctx.send_viewport_cmd(egui::ViewportCommand::Close);
        }
    }
}

fn button(ui: &mut egui::Ui, text: &str, width: f32) {
    let (rect, _) = ui.allocate_exact_size(Vec2::new(width, 26.0), egui::Sense::hover());
    ui.painter().rect_stroke(rect, 5.0, Stroke::new(1.0, PANEL_BORDER));
    ui.painter().text(
        rect.center(),
        egui::Align2::CENTER_CENTER,
        text,
        FontId::new(11.0, FontFamily::Proportional),
        MUTED,
    );
}

fn main() -> eframe::Result<()> {
    let path = std::env::args().nth(1).unwrap_or_else(|| "data/connections.tsv".to_string());
    let data = load(&path);
    let options = eframe::NativeOptions {
        viewport: egui::ViewportBuilder::default()
            .with_inner_size([986.0, 701.0])
            .with_title("Instinct Direct Bridge X"),
        ..Default::default()
    };
    eframe::run_native("connections-egui", options, Box::new(|_cc| Ok(Box::new(App { data, started: std::time::Instant::now() }))))
}
