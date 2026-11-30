#!/bin/sh
#
# AutoZapret для OpenWrt — общая часть: настройки, аргументы движка, правила firewall.
#
# Файл живёт в двух ролях:
#   1) его подключает /etc/init.d/autozapret и получает функции (AZ_SOURCED=1);
#   2) его запускают руками как команду — тогда работает CLI (status/args/check/...).
#
# Только POSIX sh: на роутере busybox ash, bash там нет. Никаких local, [[ ]],
# массивов и ${var//pat/rep} — они есть не везде.

APP_NAME="autozapret"
APP_VERSION="0.1.0"

# ---------------------------------------------------------------- пути

# Пути можно подменить переменными окружения: это нужно для проверки логики
# без роутера (и для стенда, где каталоги лежат не на своих местах).
AZ_ETC="${AZ_ETC:-/etc/autozapret}"
AZ_STRATEGY_DIR="${AZ_STRATEGY_DIR:-$AZ_ETC/strategies}"
AZ_LIST_DIR="${AZ_LIST_DIR:-$AZ_ETC/lists}"
AZ_SHARE="${AZ_SHARE:-/usr/share/autozapret}"
AZ_FAKE_DIR="${AZ_FAKE_DIR:-$AZ_SHARE/fakes}"

# ---------------------------------------------------------------- константы связи «правила <-> движок»

# Бит, которым nfqws помечает свои же подставные пакеты. Правила пропускают
# мимо очереди всё, что уже помечено: без этого подставной пакет попадёт в
# очередь снова, и получится петля.
AZ_MARK="0x40000000"

# Отдельная цепочка/таблица: снять наши правила одной командой, не задев
# чужие (на роутере рядом живут fw4, Podkop, SQM и прочее).
AZ_CHAIN_OUT="AUTOZAPRET"
AZ_CHAIN_IN="AUTOZAPRET_IN"
AZ_NFT_FAMILY="ip"
AZ_NFT_TABLE="autozapret"
AZ_NFT_CHAIN_OUT="post"
AZ_NFT_CHAIN_IN="pre"

# ---------------------------------------------------------------- журнал

# Пишем и в syslog (logread), и в stderr: при запуске из init stderr уходит
# на консоль, при вызове руками — в терминал.
az_log() {
	logger -t autozapret "$*" 2>/dev/null
	echo "autozapret: $*" >&2
}

# ---------------------------------------------------------------- настройки (UCI)

# Значения по умолчанию. Нужны, чтобы скрипт работал даже с пустым конфигом:
# отсутствие опции не должно означать «непонятно что».
AZ_ENABLED=0
AZ_STRATEGY="general"
AZ_ENGINE="$AZ_SHARE/nfqws"
AZ_QNUM=200
AZ_PORTS_TCP="80,443"
AZ_PORTS_UDP="443"
AZ_USER="daemon"
AZ_FWMARK="$AZ_MARK"
AZ_HOSTLISTS=""
AZ_HOSTLISTS_EXCLUDE=""

az_load_config() {
	AZ_ENABLED=$(uci -q get autozapret.main.enabled)
	[ -n "$AZ_ENABLED" ] || AZ_ENABLED=0

	AZ_STRATEGY=$(uci -q get autozapret.main.strategy)
	[ -n "$AZ_STRATEGY" ] || AZ_STRATEGY="general"

	AZ_ENGINE=$(uci -q get autozapret.main.engine)
	[ -n "$AZ_ENGINE" ] || AZ_ENGINE="$AZ_SHARE/nfqws"

	AZ_QNUM=$(uci -q get autozapret.main.queue_num)
	[ -n "$AZ_QNUM" ] || AZ_QNUM=200

	AZ_PORTS_TCP=$(uci -q get autozapret.main.ports_tcp)
	[ -n "$AZ_PORTS_TCP" ] || AZ_PORTS_TCP="80,443"

	AZ_PORTS_UDP=$(uci -q get autozapret.main.ports_udp)
	[ -n "$AZ_PORTS_UDP" ] || AZ_PORTS_UDP="443"

	AZ_USER=$(uci -q get autozapret.main.user)
	[ -n "$AZ_USER" ] || AZ_USER="daemon"

	AZ_FWMARK=$(uci -q get autozapret.main.fwmark)
	[ -n "$AZ_FWMARK" ] || AZ_FWMARK="$AZ_MARK"

	# Списки — именно списки UCI, поэтому uci отдаёт их через пробел.
	AZ_HOSTLISTS=$(uci -q get autozapret.main.hostlist)
	AZ_HOSTLISTS_EXCLUDE=$(uci -q get autozapret.main.hostlist_exclude)
}

az_strategy_file() {
	printf '%s/%s.conf' "$AZ_STRATEGY_DIR" "$AZ_STRATEGY"
}

# ---------------------------------------------------------------- стратегия -> аргументы

# Печатает аргументы nfqws одной строкой. Возвращает 1, если стратегии нет,
# она пуста или содержит опции, которые сервис забирает себе.
#
# Файл стратегии читается как ДАННЫЕ, без eval: строка с пробелами — это
# несколько аргументов, «#» — комментарий. eval здесь был бы дырой: файл
# стратегии может прийти от другого человека.
az_build_args() {
	_sf=$(az_strategy_file)

	[ -f "$_sf" ] || { az_log "стратегия не найдена: $_sf"; return 1; }

	_args=""

	while IFS= read -r _line || [ -n "$_line" ]; do
		# CRLF: файл могли отредактировать на Windows
		_line=$(printf '%s' "$_line" | tr -d '\r')

		# строка целиком комментарий
		case "$_line" in
			'#'*) continue ;;
		esac

		# хвостовой комментарий: только « #...», чтобы не срезать «#» внутри аргумента
		_line=$(printf '%s' "$_line" | sed -e 's/[[:space:]]#.*$//')

		# ${FAKES} и ${LISTS} — чтобы файл стратегии не зависел от пути установки
		_line=$(printf '%s' "$_line" \
			| sed -e "s|\\\${FAKES}|$AZ_FAKE_DIR|g" -e "s|\\\${LISTS}|$AZ_LIST_DIR|g")

		set -f
		set -- $_line
		set +f
		[ $# -gt 0 ] || continue

		for _tok in "$@"; do
			case "$_tok" in
				--qnum=*|--dpi-desync-fwmark=*|--user=*|--uid=*|--pidfile=*|--daemon)
					az_log "стратегия $_sf задаёт $_tok — это ломает связку с правилами firewall, уберите из файла"
					return 1
					;;
			esac
			_args="$_args $_tok"
		done
	done < "$_sf"

	# Пустая стратегия — это не «работает по умолчанию», а отказ запуска:
	# иначе движок поднимется, правила встанут, и обхода не будет ни для кого.
	[ -n "$_args" ] || { az_log "стратегия $_sf пуста (нет ни одной строки с аргументами)"; return 1; }

	printf '%s' "${_args# }"
}

# Полная командная строка: то, что сервис отдаёт nfqws.
az_full_args() {
	_sargs=$(az_build_args) || return 1

	_base="--qnum=$AZ_QNUM"
	[ -n "$AZ_FWMARK" ] && _base="$_base --dpi-desync-fwmark=$AZ_FWMARK"

	# root означает «не сбрасывать права». Так у человека остаётся выход,
	# если конкретная сборка nfqws не умеет --user.
	if [ -n "$AZ_USER" ] && [ "$AZ_USER" != "root" ]; then
		_base="$_base --user=$AZ_USER"
	fi

	for _hl in $AZ_HOSTLISTS; do
		if [ -f "$_hl" ]; then
			_base="$_base --hostlist=$_hl"
		else
			az_log "список хостов не найден, пропущен: $_hl"
		fi
	done

	for _hl in $AZ_HOSTLISTS_EXCLUDE; do
		if [ -f "$_hl" ]; then
			_base="$_base --hostlist-exclude=$_hl"
		else
			az_log "список исключений не найден, пропущен: $_hl"
		fi
	done

	printf '%s %s' "$_base" "$_sargs"
}

# ---------------------------------------------------------------- проверка аргументов

# Единственная честная проверка — прогнать аргументы через --dry-run самого
# движка. Наличие опции в бинарнике ничего не говорит о том, что комбинация
# запустится, а узнать об этом после установки правил уже поздно.
az_check() {
	_cargs=$(az_full_args) || return 1

	[ -x "$AZ_ENGINE" ] || { az_log "движок не найден или не исполняемый: $AZ_ENGINE"; return 1; }

	# set -f: аргументы подставляются без кавычек (так их и получает nfqws),
	# и «*» внутри аргумента не должен превратиться в список файлов каталога.
	set -f
	_out=$("$AZ_ENGINE" --dry-run $_cargs 2>&1)
	_rc=$?
	set +f

	if [ $_rc -ne 0 ]; then
		az_log "движок отверг аргументы (код $_rc):"
		printf '%s\n' "$_out" >&2
		return 1
	fi

	# Предупреждения движка (например про fake на каждый пакет) не ошибка,
	# но молчать о них нельзя. Обычный вывод --dry-run («parameters verified»,
	# uid/gid) не печатаем: иначе на каждой загрузке в лог уезжает шум.
	if [ -n "$_out" ]; then
		case "$_out" in
			*WARNING*|*ERROR*|*TRASH*)
				az_log "движок предупреждает:"
				printf '%s\n' "$_out" >&2
				;;
		esac
	fi

	return 0
}

# ---------------------------------------------------------------- firewall: выбор backend

# Определяем по наличию команды, а не по версии OpenWrt: в 22.03+ обычно nft,
# в 21.02 и старше — iptables, но бывает и смесь (nftables установлен, а
# firewall3 работает через iptables).
az_fw_backend() {
	if command -v nft >/dev/null 2>&1; then
		echo nft
		return 0
	fi
	if command -v iptables >/dev/null 2>&1; then
		echo iptables
		return 0
	fi
	echo ""
	return 1
}

# ---------------------------------------------------------------- firewall: nftables

# Правила в отдельной таблице ip autozapret: снимаются одной командой
# (`nft delete table ip autozapret`) и не мешают чужим правилам в mangle.
#
# queue ... bypass — не украшение: если nfqws умрёт, ядро без bypass
# выбрасывает попавшие в очередь пакеты, и сети нет вовсе. С bypass пакет
# просто идёт дальше.
az_fw_apply_nft() {
	az_fw_remove_nft

	nft add table "$AZ_NFT_FAMILY" "$AZ_NFT_TABLE" || return 1

	nft add chain "$AZ_NFT_FAMILY" "$AZ_NFT_TABLE" "$AZ_NFT_CHAIN_OUT" \
		'{ type filter hook postrouting priority mangle ; }' || return 1

	if [ -n "$AZ_PORTS_TCP" ]; then
		nft add rule "$AZ_NFT_FAMILY" "$AZ_NFT_TABLE" "$AZ_NFT_CHAIN_OUT" \
			meta mark and "$AZ_FWMARK" == 0 \
			tcp dport "{" "$AZ_PORTS_TCP" "}" \
			ct original packets 1-6 \
			queue num "$AZ_QNUM" bypass || return 1
	fi

	if [ -n "$AZ_PORTS_UDP" ]; then
		nft add rule "$AZ_NFT_FAMILY" "$AZ_NFT_TABLE" "$AZ_NFT_CHAIN_OUT" \
			meta mark and "$AZ_FWMARK" == 0 \
			udp dport "{" "$AZ_PORTS_UDP" "}" \
			ct original packets 1-6 \
			queue num "$AZ_QNUM" bypass || return 1
	fi

	# Ответные пакеты первых шагов: нужны автосписку хостов, который учится
	# на повторных попытках. Без этой ветки он «не видит» блокировку.
	if [ -n "$AZ_PORTS_TCP" ]; then
		nft add chain "$AZ_NFT_FAMILY" "$AZ_NFT_TABLE" "$AZ_NFT_CHAIN_IN" \
			'{ type filter hook prerouting priority filter ; }' || return 1

		nft add rule "$AZ_NFT_FAMILY" "$AZ_NFT_TABLE" "$AZ_NFT_CHAIN_IN" \
			tcp sport "{" "$AZ_PORTS_TCP" "}" \
			ct reply packets 1-3 \
			queue num "$AZ_QNUM" bypass || return 1
	fi

	return 0
}

az_fw_remove_nft() {
	nft delete table "$AZ_NFT_FAMILY" "$AZ_NFT_TABLE" 2>/dev/null
	return 0
}

# ---------------------------------------------------------------- firewall: iptables

# Синтаксис из docs/iptables.txt upstream zapret: connbytes 1:6 ограничивает
# перехват первыми пакетами соединения. Без этого ограничения через userspace
# пойдёт весь поток, и роутер на MT7621 просто захлебнётся.
az_fw_apply_iptables() {
	az_fw_remove_iptables

	iptables -t mangle -N "$AZ_CHAIN_OUT" || return 1
	iptables -t mangle -A POSTROUTING -j "$AZ_CHAIN_OUT" || return 1

	if [ -n "$AZ_PORTS_TCP" ]; then
		iptables -t mangle -A "$AZ_CHAIN_OUT" \
			-p tcp -m multiport --dports "$AZ_PORTS_TCP" \
			-m connbytes --connbytes-dir=original --connbytes-mode=packets --connbytes 1:6 \
			-m mark ! --mark "$AZ_FWMARK/$AZ_FWMARK" \
			-j NFQUEUE --queue-num "$AZ_QNUM" --queue-bypass || return 1
	fi

	if [ -n "$AZ_PORTS_UDP" ]; then
		iptables -t mangle -A "$AZ_CHAIN_OUT" \
			-p udp -m multiport --dports "$AZ_PORTS_UDP" \
			-m connbytes --connbytes-dir=original --connbytes-mode=packets --connbytes 1:6 \
			-m mark ! --mark "$AZ_FWMARK/$AZ_FWMARK" \
			-j NFQUEUE --queue-num "$AZ_QNUM" --queue-bypass || return 1
	fi

	if [ -n "$AZ_PORTS_TCP" ]; then
		iptables -t mangle -N "$AZ_CHAIN_IN" || return 1
		iptables -t mangle -A PREROUTING -j "$AZ_CHAIN_IN" || return 1

		iptables -t mangle -A "$AZ_CHAIN_IN" \
			-p tcp -m multiport --sports "$AZ_PORTS_TCP" \
			-m connbytes --connbytes-dir=reply --connbytes-mode=packets --connbytes 1:3 \
			-m mark ! --mark "$AZ_FWMARK/$AZ_FWMARK" \
			-j NFQUEUE --queue-num "$AZ_QNUM" --queue-bypass || return 1
	fi

	return 0
}

az_fw_remove_iptables() {
	iptables -t mangle -D POSTROUTING -j "$AZ_CHAIN_OUT" 2>/dev/null
	iptables -t mangle -F "$AZ_CHAIN_OUT" 2>/dev/null
	iptables -t mangle -X "$AZ_CHAIN_OUT" 2>/dev/null

	iptables -t mangle -D PREROUTING -j "$AZ_CHAIN_IN" 2>/dev/null
	iptables -t mangle -F "$AZ_CHAIN_IN" 2>/dev/null
	iptables -t mangle -X "$AZ_CHAIN_IN" 2>/dev/null

	return 0
}

# ---------------------------------------------------------------- firewall: снаружи

az_fw_apply() {
	_backend=$(az_fw_backend)

	case "$_backend" in
		nft)
			az_fw_apply_nft || { az_log "nft не смог поставить правила"; return 1; }
			;;
		iptables)
			az_fw_apply_iptables || { az_log "iptables не смог поставить правила"; return 1; }
			;;
		*)
			az_log "нет ни nft, ни iptables — правила ставить нечем"
			return 1
			;;
	esac

	return 0
}

# Идемпотентно: повторный вызов на уже снятых правилах — не ошибка.
az_fw_remove() {
	case "$(az_fw_backend)" in
		nft) az_fw_remove_nft ;;
		iptables) az_fw_remove_iptables ;;
		*) return 0 ;;
	esac
	return 0
}

az_fw_present() {
	case "$(az_fw_backend)" in
		nft)
			if nft list table "$AZ_NFT_FAMILY" "$AZ_NFT_TABLE" >/dev/null 2>&1; then
				echo "yes"
			else
				echo "no"
			fi
			;;
		iptables)
			if iptables -t mangle -S "$AZ_CHAIN_OUT" >/dev/null 2>&1; then
				echo "yes"
			else
				echo "no"
			fi
			;;
		*)
			echo "unknown"
			;;
	esac
}

az_fw_show() {
	case "$(az_fw_backend)" in
		nft) nft list table "$AZ_NFT_FAMILY" "$AZ_NFT_TABLE" 2>&1 ;;
		iptables)
			echo "== $AZ_CHAIN_OUT =="
			iptables -t mangle -S "$AZ_CHAIN_OUT" 2>&1
			echo "== $AZ_CHAIN_IN =="
			iptables -t mangle -S "$AZ_CHAIN_IN" 2>&1
			;;
		*) az_log "нет ни nft, ни iptables" ;;
	esac
}

# ---------------------------------------------------------------- процесс

az_pid() {
	if command -v pgrep >/dev/null 2>&1; then
		pgrep -f "$AZ_ENGINE" 2>/dev/null | head -n 1
		return 0
	fi
	# Запасной путь: имя файла движка. Может поймать чужой nfqws — поэтому
	# основной путь всё-таки pgrep по полному пути.
	pidof "${AZ_ENGINE##*/}" 2>/dev/null
}

az_running() {
	[ -n "$(az_pid)" ]
}

# ---------------------------------------------------------------- CLI

az_list_strategies() {
	echo "Каталог: $AZ_STRATEGY_DIR"
	echo ""
	_found=0
	for _f in "$AZ_STRATEGY_DIR"/*.conf; do
		[ -f "$_f" ] || continue
		_found=1
		_name="${_f##*/}"
		_name="${_name%.conf}"
		_mark=""
		[ "$_name" = "$AZ_STRATEGY" ] && _mark=" *"
		_desc=$(sed -n -e 's/^#[[:space:]]*//p' "$_f" | head -n 1)
		printf '  %-16s %s%s\n' "$_name" "$_desc" "$_mark"
	done
	[ $_found -eq 1 ] || echo "  (пусто — ни одного файла .conf)"
	echo ""
	echo "  * — выбрана в /etc/config/autozapret"
}

az_cmd_status() {
	echo "$APP_NAME $APP_VERSION"
	echo ""

	if [ -e "/etc/rc.d/S99$APP_NAME" ]; then
		echo "автозапуск:  включён"
	else
		echo "автозапуск:  выключен (/etc/init.d/$APP_NAME enable)"
	fi

	if [ "$AZ_ENABLED" = "1" ]; then
		echo "обход:       разрешён (option enabled '1')"
	else
		echo "обход:       запрещён (option enabled '0')"
	fi

	echo "стратегия:   $AZ_STRATEGY -> $(az_strategy_file)"
	echo "движок:      $AZ_ENGINE"

	if [ -x "$AZ_ENGINE" ]; then
		echo "             найден"
	else
		echo "             НЕ НАЙДЕН (положите nfqws по этому пути)"
	fi

	echo "очередь:     $AZ_QNUM, mark $AZ_FWMARK"
	echo "порты:       tcp $AZ_PORTS_TCP, udp $AZ_PORTS_UDP"
	echo "firewall:    $(az_fw_backend) (правила: $(az_fw_present))"

	_pid=$(az_pid)
	if [ -n "$_pid" ]; then
		echo "процесс:     работает (pid $_pid)"
	else
		echo "процесс:     не запущен"
	fi
}

az_cmd_args() {
	_args=$(az_full_args) || return 1
	echo "$AZ_ENGINE $_args"
}

az_cmd_rules() {
	az_fw_show
}

az_usage() {
	cat <<EOF
$APP_NAME $APP_VERSION — обход DPI на OpenWrt (nfqws + procd)

  $APP_NAME status        состояние: флаг, движок, правила, процесс
  $APP_NAME args          командная строка, которую получит nfqws
  $APP_NAME check         прогнать аргументы через --dry-run движка
  $APP_NAME rules         показать правила firewall
  $APP_NAME strategies    список файлов стратегий

Управление службой:
  /etc/init.d/$APP_NAME start|stop|restart|enable|disable

Включение обхода — два отдельных действия:
  uci set autozapret.main.enabled='1' && uci commit autozapret
  /etc/init.d/$APP_NAME enable
EOF
}

az_main() {
	_cmd="$1"
	[ $# -gt 0 ] && shift

	az_load_config

	case "$_cmd" in
		status) az_cmd_status ;;
		args) az_cmd_args ;;
		check) az_check ;;
		rules) az_cmd_rules ;;
		strategies) az_list_strategies ;;
		version) echo "$APP_NAME $APP_VERSION" ;;
		''|help|-h|--help) az_usage ;;
		*)
			az_log "неизвестная команда: $_cmd"
			az_usage
			return 1
			;;
	esac
}

# Когда файл подключают из init-скрипта, CLI не запускается: иначе аргументы
# самого init-скрипта ушли бы в az_main.
[ -n "$AZ_SOURCED" ] || az_main "$@"
