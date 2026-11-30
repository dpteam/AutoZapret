# Пакет OpenWrt для AutoZapret: служба procd + nfqws.
#
# Сборка из SDK:
#   make package/autozapret/compile V=s
#
# ВАЖНО: бинарник nfqws в пакет НЕ входит. Он архитектурно-зависимый
# (mipsel/arm/arm64/x86_64) и берётся из статических сборок zapret, поэтому
# после установки пакета его надо положить отдельно:
#   ./install.sh /path/to/nfqws
# либо просто скопировать в /usr/share/autozapret/nfqws с правами 0755.
# Без него служба установится и честно скажет «движок не найден».

include $(TOPDIR)/rules.mk

PKG_NAME:=autozapret
PKG_VERSION:=0.1.0
PKG_RELEASE:=1

PKG_LICENSE:=MIT
PKG_MAINTAINER:=AutoZapret

include $(INCLUDE_DIR)/package.mk

define Package/autozapret
  SECTION:=net
  CATEGORY:=Network
  SUBMENU:=Firewall
  TITLE:=DPI bypass (nfqws) with procd service
  URL:=https://github.com/
  # Очередь NFQUEUE и conntrack — то, без чего правила не работают вовсе.
  # Инструмент firewall (nft или iptables) намеренно НЕ в зависимостях:
  # на 21.02 это iptables, на 22.03+ nft, и требовать оба — сломать установку
  # на половине прошивок. Скрипт сам выбирает, что есть в системе.
  DEPENDS:=+kmod-nfnetlink-queue +kmod-nf-conntrack
endef

define Package/autozapret/description
  Обход DPI через nfqws: правила NFQUEUE в отдельной таблице, служба procd
  с respawn, стратегии отдельными файлами. Без UI — только командная строка.
endef

define Package/autozapret/conffiles
/etc/config/autozapret
endef

define Build/Compile
endef

define Package/autozapret/install
	$(INSTALL_DIR) $(1)/etc/init.d
	$(INSTALL_DIR) $(1)/etc/config
	$(INSTALL_DIR) $(1)/etc/hotplug.d/iface
	$(INSTALL_DIR) $(1)/etc/autozapret/strategies
	$(INSTALL_DIR) $(1)/etc/autozapret/lists
	$(INSTALL_DIR) $(1)/usr/share/autozapret/fakes
	$(INSTALL_DIR) $(1)/usr/bin

	$(INSTALL_BIN) ./files/etc/init.d/autozapret $(1)/etc/init.d/autozapret
	$(INSTALL_BIN) ./files/etc/hotplug.d/iface/90-autozapret $(1)/etc/hotplug.d/iface/90-autozapret
	$(INSTALL_CONF) ./files/etc/config/autozapret $(1)/etc/config/autozapret

	$(INSTALL_BIN) ./files/usr/share/autozapret/autozapret.sh $(1)/usr/share/autozapret/autozapret.sh
	$(INSTALL_DATA) ./files/usr/share/autozapret/fakes/*.bin $(1)/usr/share/autozapret/fakes/

	$(INSTALL_DATA) ./files/etc/autozapret/strategies/*.conf $(1)/etc/autozapret/strategies/
	$(INSTALL_DATA) ./files/etc/autozapret/lists/* $(1)/etc/autozapret/lists/

	$(LN) /usr/share/autozapret/autozapret.sh $(1)/usr/bin/autozapret
endef

# Перед удалением гасим службу: иначе правила NFQUEUE останутся в ядре,
# а снимать их будет уже нечем (init-скрипт удалён). Ошибку не считаем
# фатальной: без bypass это была бы мёртвая сеть, с bypass — просто мусор.
define Package/autozapret/prerm
	/etc/init.d/autozapret stop 2>/dev/null || true
	/etc/init.d/autozapret disable 2>/dev/null || true
	exit 0
endef

$(eval $(call BuildPackage,autozapret))
