#!/usr/bin/perl
# Writes one line for every attempt of a network namespace to reach something: a new TCP connection, a UDP datagram, a name asked from DNS and an
# address asked on the local network with ARP. Run with CAP_NET_RAW in the namespace to watch. It reads raw packets, so nothing has to cooperate.
use strict;
use warnings;
use Socket qw(inet_ntoa inet_ntop AF_INET6);

$| = 1;
# AF_PACKET, SOCK_RAW, all protocols.
socket(my $socket, 17, 3, unpack('S', pack('n', 0x0003))) or die "socket: $!";
print "watching\n";

sub name_of {
    my ($dns) = @_;
    return undef if length($dns) < 17 or (unpack('n', substr($dns, 2, 2)) & 0x8000);
    my ($at, @labels) = (12);
    while ($at < length($dns)) {
        my $length = ord(substr($dns, $at, 1));
        last if $length == 0 or $length > 63;
        push @labels, substr($dns, $at + 1, $length);
        $at += 1 + $length;
    }
    return join '.', @labels;
}

sub transport {
    my ($protocol, $destination, $rest) = @_;
    if ($protocol == 6 and length($rest) >= 14) {
        my ($port, $flags) = (unpack('n', substr($rest, 2, 2)), ord(substr($rest, 13, 1)));
        print "tcp $destination $port\n" if ($flags & 0x12) == 0x02;
    } elsif ($protocol == 17 and length($rest) >= 8) {
        my $port = unpack('n', substr($rest, 2, 2));
        # Docker's DNS listens on a port of its own behind 127.0.0.11.
        my $name = ($destination eq '127.0.0.11' or $port == 53) ? name_of(substr($rest, 8)) : undef;
        print defined $name ? "dns $name\n" : "udp $destination $port\n";
    }
}

while (1) {
    my $from = recv($socket, my $frame, 65535, 0);
    next unless defined $from and length($from) >= 11 and length($frame) >= 14;
    # Only what leaves: on the loopback interface every packet is seen a second time as it arrives.
    next unless unpack('C', substr($from, 10, 1)) == 4;
    my $type = unpack('n', substr($frame, 12, 2));
    my $packet = substr($frame, 14);
    if ($type == 0x0800 and length($packet) >= 20) {
        my $header = (ord($packet) & 0x0f) * 4;
        next if unpack('n', substr($packet, 6, 2)) & 0x1fff;    # not the first fragment
        transport(ord(substr($packet, 9, 1)), inet_ntoa(substr($packet, 16, 4)), substr($packet, $header));
    } elsif ($type == 0x86dd and length($packet) >= 40) {
        transport(ord(substr($packet, 6, 1)), inet_ntop(AF_INET6, substr($packet, 24, 16)), substr($packet, 40));
    } elsif ($type == 0x0806 and length($packet) >= 28 and unpack('n', substr($packet, 6, 2)) == 1) {
        print 'arp ' . inet_ntoa(substr($packet, 24, 4)) . "\n";
    }
}
