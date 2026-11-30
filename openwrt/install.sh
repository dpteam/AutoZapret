#!/bin/sh
#
# AutoZapret на OpenWrt — установка без пакета.
#
#   ./install.sh                      поставить всё, кроме движка
#   ./install.sh /path/to/nfqws       поставить и положить движок
#   ./install.sh --remove             снять программу, оставив настройки
#   ./install.sh --remove --purge     снять программу и настройки
#
# Скрипт НЕ включает обход: enabled остаётся 0. Включение — отдельное
# действие, потому что перехват трафика на роутере не должен появляться
# как побочный эффект установки.

set -u

PROG="autozapret"
SRC_DIR=$(cd "$(dirname "$0")" && pwd)
FILES="$SRC_DIR/files"

ENGINE_DIR="/usr/share/autozapret"
ENGINE="$ENGINE_DIR/nfqws"
INIT="/etc/init.d/$PROG"
CONFIG="/etc/config/$PROG"
ETC_DIR="/etc/$PROG"

MODE="install"
PURGE=0
BIN=""

usage() {
	cat <<EOF
$PROG install.sh — установка на OpenWrt

  ./install.sh [путь-к-nfqws]   установить (без движка — только файлы)
  ./install.sh --remove         снять программу, настройки оставить
  ./install.sh --remove --purge снять программу вместе с настройками
  ./install.sh --help           эта справка
EOF
}

die() {
	echo "ошибка: $*" >&2
	exit 1
}

# ---------------------------------------------------------------- разбор аргументов

while [ $# -gt 0 ]; do
	case "$1" in
		--remove) MODE="remove" ;;
		--purge) MODE="remove"; PURGE=1 ;;
		-h|--help) usage; exit 0 ;;
		-*) echo "неизвестный ключ: $1" >&2; usage; exit 1 ;;
		*)
			[ -z "$BIN" ] || die "движок уже указан: $BIN"
			BIN="$1"
			;;
	esac
	shift
done

[ "$(id -u)" = "0" ] || die "нужен root"

# ---------------------------------------------------------------- архитектура

# Что за сборка нужна этому роутеру. Размеры — из проверенных статических
# сборок zapret; они помогают отличить «не тот файл» ещё до установки.
# Всегда возвращает 0: неизвестная архитектура — это текст для человека,
# а не ошибка функции (проверка ELF живёт отдельно, в arch_expect).
arch_hint() {
	case "$(uname -m)" in
		mipsel) echo "mipsel (MT7621 и большинство MIPS-роутеров, ~141904 Б)" ;;
		mips) echo "mips big-endian (~141904 Б), проверьте порядок байт" ;;
		armv7l|armv6l|armv7*) echo "arm (~121688 Б)" ;;
		aarch64|arm64) echo "arm64 (~125444 Б)" ;;
		x86_64|amd64) echo "x86_64" ;;
		*) echo "неизвестная ($(uname -m)) — сборку придётся выбрать вручную" ;;
	esac
	return 0
}

# Машинный код ELF: ловит «прислали сборку не под этот роутер».
# $1 — файл; печатает «машина/порядок-байт», например «mips/le».
elf_id() {
	_bytes=$(od -An -tu1 -N20 "$1" 2>/dev/null)
	[ -n "$_bytes" ] || return 1

	set -- $_bytes
	[ $# -ge 20 ] || return 1

	# EI_DATA: 1 = little-endian, 2 = big-endian
	_data=$6
	# e_machine: два байта по смещению 18 (позиционные параметры ${19} и ${20};
	# $_19 здесь было бы переменной с именем «_19», а не параметром)
	case "$_data" in
		1) _mach=$(( ${19} + ${20} * 256 )) ;;
		2) _mach=$(( ${19} * 256 + ${20} )) ;;
		*) return 1 ;;
	esac

	case "$_mach" in
		8) _name="mips" ;;
		40) _name="arm" ;;
		183) _name="arm64" ;;
		62) _name="x86_64" ;;
		3) _name="x86" ;;
		*) _name="unknown($_mach)" ;;
	esac

	case "$_data" in
		1) _end="le" ;;
		2) _end="be" ;;
		*) _end="?" ;;
	esac

	echo "$_name/$_end"
}

# Ожидаемый ELF для текущей платформы.
arch_expect() {
	case "$(uname -m)" in
		mipsel) echo "mips/le" ;;
		mips) echo "mips/be" ;;
		armv7l|armv6l|armv7*) echo "arm/le" ;;
		aarch64|arm64) echo "arm64/le" ;;
		x86_64|amd64) echo "x86_64/le" ;;
		*) echo "" ;;
	esac
}

check_engine_file() {
	[ -f "$1" ] || die "нет такого файла: $1"
	[ -s "$1" ] || die "файл пустой: $1"

	_magic=$(head -c 4 "$1" | od -An -tx1 | tr -d ' \n')
	[ "$_magic" = "7f454c46" ] || die "$1 — не Linux-бинарник (нет ELF-заголовка). Скачан архив вместо nfqws?"

	_got=$(elf_id "$1")
	_want=$(arch_expect)

	if [ -n "$_got" ] && [ -n "$_want" ] && [ "$_got" != "$_want" ]; then
		die "сборка не под этот роутер: файл $_got, нужен $_want (нужна: $(arch_hint))"
	fi
}

# ---------------------------------------------------------------- установка файлов

install_file() {
	# $1 src, $2 dst, $3 режим, $4 = 1 — не перезаписывать существующий
	[ -f "$1" ] || die "в комплекте нет файла $1 (запускать из распакованного каталога)"

	mkdir -p "$(dirname "$2")" || die "не удалось создать каталог для $2"

	if [ "${4:-0}" = "1" ] && [ -f "$2" ]; then
		echo "  оставлен прежний: $2"
		return 0
	fi

	cp -f "$1" "$2" || die "не удалось скопировать $2"
	chmod "$3" "$2" || die "не удалось выставить права на $2"
	echo "  $2"
}

do_install() {
	[ -d "$FILES" ] || die "нет каталога $FILES — запускайте ./install.sh из каталога openwrt"

	echo "AutoZapret для OpenWrt: установка"
	echo ""
	echo "архитектура: $(uname -m) -> $(arch_hint)"
	echo ""

	echo "Файлы службы:"
	install_file "$FILES/etc/init.d/$PROG" "$INIT" 0755 0
	install_file "$FILES/etc/hotplug.d/iface/90-$PROG" "/etc/hotplug.d/iface/90-$PROG" 0755 0
	install_file "$FILES/usr/share/$PROG/$PROG.sh" "$ENGINE_DIR/$PROG.sh" 0755 0

	echo ""
	echo "Настройки (существующие не перезаписываются):"
	install_file "$FILES/etc/config/$PROG" "$CONFIG" 0644 1

	# Стратегии и списки: свои файлы человека важнее поставки, поэтому
	# существующие не трогаем — иначе обновление молча сотрёт его правки.
	for _f in "$FILES/etc/$PROG/strategies/"*.conf; do
		[ -f "$_f" ] || continue
		install_file "$_f" "$ETC_DIR/strategies/${_f##*/}" 0644 1
	done

	for _f in "$FILES/etc/$PROG/lists/"*; do
		[ -f "$_f" ] || continue
		install_file "$_f" "$ETC_DIR/lists/${_f##*/}" 0644 1
	done

	for _f in "$FILES/usr/share/$PROG/fakes/"*.bin; do
		[ -f "$_f" ] || continue
		install_file "$_f" "$ENGINE_DIR/fakes/${_f##*/}" 0644 1
	done

	# Короткая команда вместо длинного пути.
	ln -sf "$ENGINE_DIR/$PROG.sh" "/usr/bin/$PROG"

	echo ""
	echo "Движок:"
	if [ -n "$BIN" ]; then
		check_engine_file "$BIN"
		install_file "$BIN" "$ENGINE" 0755 0
	elif [ -x "$ENGINE" ]; then
		echo "  уже на месте: $ENGINE"
	else
		echo "  НЕ установлен — обход не запустится."
		echo ""
		echo "  Нужна статическая сборка nfqws под этот роутер:"
		echo "    $(arch_hint)"
		echo ""
		echo "  Возьмите её из статических сборок zapret и повторите:"
		echo "    ./install.sh /path/to/nfqws"
		echo ""
	fi

	echo ""
	echo "Обход НЕ включён. Дальше — три отдельные команды:"
	echo ""
	echo "  uci set $PROG.main.enabled='1'      # разрешить обход"
	echo "  uci commit $PROG"
	echo "  $INIT enable                        # запускать при загрузке"
	echo "  $INIT start                         # запустить сейчас"
	echo ""
	echo "Проверка: $INIT status  и  $PROG status"
	echo "Перед включением прочитайте раздел про flow offloading в README."
}

# ---------------------------------------------------------------- удаление

do_remove() {
	echo "AutoZapret для OpenWrt: удаление"

	if [ -x "$INIT" ]; then
		# stop снимает правила firewall, disable убирает автозапуск.
		# Оба шага ДО удаления файлов: иначе снимать правила будет нечем.
		"$INIT" stop 2>/dev/null
		"$INIT" disable 2>/dev/null
	fi

	rm -f "$INIT"
	rm -f "/etc/hotplug.d/iface/90-$PROG"
	rm -f "/usr/bin/$PROG"
	rm -rf "$ENGINE_DIR"

	echo "  снято: $INIT, /etc/hotplug.d/iface/90-$PROG, $ENGINE_DIR, /usr/bin/$PROG"

	# Остатки правил: если stop не сработал, очередь осталась бы с bypass,
	# то есть не смертельно, но лучше сказать об этом вслух.
	if command -v nft >/dev/null 2>&1 && nft list table ip $PROG >/dev/null 2>&1; then
		echo "  внимание: таблица ip $PROG ещё существует, снимите: nft delete table ip $PROG"
	fi
	if command -v iptables >/dev/null 2>&1 && iptables -t mangle -S AUTOZAPRET >/dev/null 2>&1; then
		echo "  внимание: цепочка AUTOZAPRET ещё существует, снимите: iptables -t mangle -F AUTOZAPRET && iptables -t mangle -X AUTOZAPRET"
	fi

	if [ "$PURGE" = "1" ]; then
		rm -f "$CONFIG"
		rm -rf "$ETC_DIR"
		echo "  удалено вместе с настройками: $CONFIG, $ETC_DIR"
	else
		echo ""
		echo "Настройки и стратегии оставлены на месте — это отдельное решение:"
		echo "  $CONFIG"
		echo "  $ETC_DIR (strategies, lists)"
		echo ""
		echo "Удалить и их: ./install.sh --remove --purge"
	fi
}

# ---------------------------------------------------------------- поехали

case "$MODE" in
	install) do_install ;;
	remove) do_remove ;;
esac
