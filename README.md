<div align="center">

<img src="Assets/Square150x150Logo.scale-200.png" width="128" alt="IptvPlayer" />

# IptvPlayer

**Плеер IPTV для Windows** — живое телевидение, архив передач, фильмы из плейлиста и локальные видеофайлы.

[![Latest release](https://img.shields.io/github/v/release/bigwolfys79/IptvPlayer?style=flat-square&label=%D0%B2%D0%B5%D1%80%D1%81%D0%B8%D1%8F)](https://github.com/bigwolfys79/IptvPlayer/releases/latest)
[![Downloads](https://img.shields.io/github/downloads/bigwolfys79/IptvPlayer/total?style=flat-square&label=%D1%81%D0%BA%D0%B0%D1%87%D0%B8%D0%B2%D0%B0%D0%BD%D0%B8%D0%B9)](https://github.com/bigwolfys79/IptvPlayer/releases)
[![License](https://img.shields.io/badge/%D0%BB%D0%B8%D1%86%D0%B5%D0%BD%D0%B7%D0%B8%D1%8F-Prosperity%203.0.0-blue?style=flat-square)](LICENSE)
![Platform](https://img.shields.io/badge/Windows-10%2F11%20x64-0078D4?style=flat-square)

[Скачать установщик](https://github.com/bigwolfys79/IptvPlayer/releases/latest) · [Возможности](#возможности) · [Установка](#установка) · [Лицензия](#лицензия)

</div>

## Возможности

### Поддерживаемые форматы

| | |
|:---|:---|
| **Плейлисты** | M3U, M3U8 — по ссылке или из файла |
| **Потоки** | HLS, HTTP, UDP — что отдаёт провайдер |
| **Видеокодеки** | H.264, HEVC (H.265), AV1 и любые другие, которые декодирует FFmpeg |
| **Аудиокодеки** | AAC, AC-3 / Dolby Digital, DTS и другие |
| **Локальные файлы** | MKV, MP4, AVI, MOV, WebM, WMV, FLV и другие |

### Телевидение
- Живые каналы с логотипами, группами и обновлением плейлиста по расписанию
- Аппаратное (GPU) и программное (CPU) декодирование
- Упреждающая буферизация — старт без фризов, автоподключение к резервному узлу CDN
- Автовосстановление зависшего потока
- Телепрограмма (EPG, XMLTV) с напоминаниями
- Избранные каналы, родительский контроль, трей

### Архив передач
- Перемотка по передачам, если провайдер отдаёт архив в плейлисте
- Пауза с сохранением позиции, прогресс текущей передачи
- Запись до 3 передач параллельно и по расписанию

### Фильмы из плейлиста
- Фильмы и сериалы из VOD-раздела плейлиста — в сетке с постерами, поиском и фильтрами
- Пауза, перемотка, возобновление просмотра
- Для сериалов — выбор сезона, серии и озвучки прямо в плеере
- Скачивание в выбранном качестве с докачкой после обрыва

### Локальное видео
- Открытие видеофайла с диска, пауза и перемотка

### Плеер
- Режимы отображения: вписать / растянуть / обрезать, аппаратный апскейл (RTX VSR / Intel VSR / FSR)
- Усиление и нормализация громкости до 200 %
- Полноэкранный режим, мини-плеер, режим «поверх всех окон»
- Статистика потока (кодеки, битрейты, декодер)
- Светлая и тёмная темы, русский и английский интерфейс

## Установка

1. Скачайте установщик из раздела [Releases](https://github.com/bigwolfys79/IptvPlayer/releases/latest)
2. Запустите `IptvPlayer-Setup-<версия>-x64.exe`
3. Добавьте плейлист

**Требования:** Windows 10 / 11, x64.

Настройки хранятся в `%LocalAppData%\IptvPlayer`, логи — в `%LocalAppData%\IptvPlayer\logs`.

## Горячие клавиши

| Клавиша | Действие |
|:---:|:---|
| <kbd>F1</kbd> | Справка по всем горячим клавишам |
| <kbd>Ctrl</kbd> + <kbd>J</kbd> | Статистика потока |

## Сборка из исходников

```powershell
dotnet publish IptvPlayer.csproj -c Release -p:PublishProfile=win-x64
& "$env:LOCALAPPDATA\Programs\Inno Setup 7\ISCC.exe" installer\IptvPlayer.iss
```

Результат: `installer\output\IptvPlayer-Setup-<версия>-x64.exe`.

## Лицензия

Проект распространяется под лицензией **Prosperity Public License 3.0.0**: бесплатен для некоммерческого и личного использования, коммерческое использование ограничено 30-дневным пробным периодом. Подробности — в файле [LICENSE](LICENSE).
